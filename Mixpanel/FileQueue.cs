using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace mixpanel
{
    /// <summary>
    /// One queue of unsent payloads (events or People updates), saved as JSON Lines files in one
    /// folder. New payloads go to the open file, mpq1-N.jsonl.tmp. A full file is sealed (fsync,
    /// then renamed to mpq1-N.jsonl), then uploaded, lowest number first.
    /// Payloads that can't be saved wait in memory until a later call saves them.
    /// Not thread-safe: only the FileStorage thread uses it, and it never calls Unity APIs.
    /// </summary>
    internal sealed class FileQueue
    {
        internal const int MaxLinesPerFile = 50;
        internal const int MaxBytesPerFile = 1024 * 1024;
        internal const int MaxFiles = 100; // up to 5,000 payloads when the files are full
        internal const int MaxPayloadsInMemory = 500; // 10% of what the files can hold

        private const string FilePrefix = "mpq1-";
        private const string SealedSuffix = ".jsonl";
        private const string OpenSuffix = ".jsonl.tmp";
        private const int WarningIntervalMs = 60 * 1000;

        // Throws on damaged bytes when reading, so the line they're in is skipped.
        private static readonly Encoding ReadEncoding = new UTF8Encoding(false, true);
        private static readonly Encoding WriteEncoding = new UTF8Encoding(false);

        // Changed only by tests.
        internal int UnopenableFileIntervalMs = 30 * 1000;

        private readonly string _folder;
        private readonly Action<string> _warn;

        private readonly Queue<string> _unsaved = new Queue<string>();
        private readonly SortedSet<long> _sealed = new SortedSet<long>();
        // Sent or dropped, but couldn't be deleted. Never read again. Tried again after the next batch is sent, or on DeleteAll.
        private readonly HashSet<long> _finished = new HashSet<long>();

        // False until the folder has been scanned, and again after any write failure.
        private bool _ready;
        private bool _deleteAllPending;
        private long _nextIndex; // never reused in a session, so a late Delete can't hit a newer file

        private FileStream _openFile;
        private long _openIndex;
        private int _openLines;
        private long _openBytes;

        private int _droppedCount;
        private Stopwatch _sinceLastWarning;
        private Stopwatch _sinceUnopenableFile;

        internal FileQueue(string folder, Action<string> warn)
        {
            _folder = folder;
            _warn = warn;
        }

        internal void Add(string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            _unsaved.Enqueue(json);
            Save();
        }

        /// <summary>
        /// Writes everything waiting in memory to the open file, in order.
        /// Returns false if that failed. The rest stays in memory for the next call.
        /// </summary>
        internal bool Save()
        {
            return Save(false);
        }

        /// <summary>
        /// Same as Save, then seals the open file.
        /// </summary>
        internal bool SaveAndSeal()
        {
            return Save(true);
        }

        /// <summary>
        /// Reads the oldest file. The batch is null when there's nothing to send, or, if this
        /// returns false, when some payloads are left that can't be saved or read now.
        /// Never skips a file that is kept, so payloads are always sent in order.
        /// The open file is sealed and read only after every older file, so it can fill up first.
        /// </summary>
        internal bool ReadOldest(out FileBatch batch)
        {
            batch = null;
            bool saved = Save(); // even if this fails, the files already saved are older and can be sent

            while (true)
            {
                if (_sealed.Count == 0)
                {
                    if (_openFile == null) return saved;
                    if (!SaveAndSeal()) return false;
                    continue;
                }

                long index = _sealed.Min;
                bool opened = false;
                string problem;
                try
                {
                    byte[] data;
                    using (FileStream file = OpenForReading(index))
                    {
                        opened = true;
                        data = ReadAll(file);
                    }
                    FileBatch parsed = ParseBatch(index, data);
                    if (parsed.Count > 0)
                    {
                        batch = parsed;
                        return true;
                    }
                    problem = "no valid data in " + data.Length + " bytes";
                }
                catch (UnauthorizedAccessException e)
                {
                    // Locked by iOS data protection, not damaged. The next flush tries it again.
                    WarnAtMostOncePerMinute("Saved data is locked and can't be read yet: " + e.Message);
                    return false;
                }
                catch (OutOfMemoryException e)
                {
                    WarnAtMostOncePerMinute("Not enough memory to read saved data: " + e.Message);
                    return false;
                }
                catch (Exception e)
                {
                    bool missing = e is FileNotFoundException || e is DirectoryNotFoundException;
                    if (!opened && !missing)
                    {
                        DropUnopenableFile(index, e);
                        return false;
                    }
                    problem = e.Message;
                }
                Finish(index);
                _warn("Dropped a saved file: " + problem);
            }
        }

        /// <summary>
        /// Deletes a batch after it was sent, and any files that couldn't be deleted earlier.
        /// Does nothing if it's already gone.
        /// </summary>
        internal void Delete(FileBatch batch)
        {
            _finished.RemoveWhere(TryDeleteFile);
            Finish(batch.Index);
        }

        /// <summary>
        /// Deletes everything, in memory and on disk. Files that can't be deleted now are never
        /// sent in this session. Deleting them is tried again after the next batch is sent, or on
        /// the next DeleteAll.
        /// </summary>
        internal void DeleteAll()
        {
            _unsaved.Clear();
            _sealed.Clear();
            CloseOpenFile();
            _ready = false;
            _deleteAllPending = true;
            Save();
        }

        /// <summary>
        /// Closes the open file without sealing it. The next scan seals it.
        /// </summary>
        internal void CloseOpenFile()
        {
            if (_openFile == null) return;
            try
            {
                _openFile.Dispose();
            }
            catch (Exception)
            {
                // Every line was already flushed.
            }
            _openFile = null;
        }

        private bool Save(bool seal)
        {
            try
            {
                if (!_ready) ScanFolder();
                while (_unsaved.Count > 0)
                {
                    AppendLine(_unsaved.Peek());
                    _unsaved.Dequeue();
                    if (_openLines >= MaxLinesPerFile || _openBytes >= MaxBytesPerFile) SealOpenFile();
                }
                if (seal) SealOpenFile();
                return true;
            }
            catch (Exception e)
            {
                DiscardPartialLine();
                CloseOpenFile();
                _ready = false; // the next call scans again, which seals the file left open here
                while (_unsaved.Count > MaxPayloadsInMemory)
                {
                    _unsaved.Dequeue();
                    _droppedCount++;
                }
                WarnAtMostOncePerMinute("Can't save to files. " + _unsaved.Count + " waiting in memory, "
                    + _droppedCount + " dropped so far: " + e.Message);
                return false;
            }
        }

        private void ScanFolder()
        {
            Directory.CreateDirectory(_folder);

            List<long> sealedFiles = new List<long>();
            List<long> leftOpen = new List<long>();
            foreach (string path in Directory.GetFiles(_folder))
            {
                string name = Path.GetFileName(path);
                long index;
                if (TryParseIndex(name, SealedSuffix, out index)) sealedFiles.Add(index);
                else if (TryParseIndex(name, OpenSuffix, out index)) leftOpen.Add(index);
                else continue;
                _nextIndex = Math.Max(_nextIndex, index + 1);
            }
            sealedFiles.RemoveAll(_finished.Contains);
            leftOpen.RemoveAll(_finished.Contains);

            if (_deleteAllPending)
            {
                _finished.RemoveWhere(TryDeleteFile);
                foreach (long index in sealedFiles) Finish(index);
                foreach (long index in leftOpen) Finish(index);
                sealedFiles.Clear();
                leftOpen.Clear();
                _deleteAllPending = false;
            }

            _sealed.Clear();
            _sealed.UnionWith(sealedFiles);
            foreach (long index in leftOpen)
            {
                bool empty = false;
                try
                {
                    empty = !SealLeftoverFile(index);
                }
                catch (Exception)
                {
                    // It can still be read and sent under its open name.
                }
                if (empty) Finish(index);
                else _sealed.Add(index);
            }
            DropFilesOverLimit();
            _ready = true;
        }

        // Returns false if the file is empty.
        private bool SealLeftoverFile(long index)
        {
            string path = OpenPath(index);
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
            {
                if (file.Length == 0) return false;
                file.Flush(true); // fsync
            }
            File.Move(path, SealedPath(index));
            return true;
        }

        private void AppendLine(string json)
        {
            byte[] line = WriteEncoding.GetBytes(json + "\n");

            // Keeps files within the limit. A payload over the limit gets a file of its own.
            if (_openBytes + line.Length > MaxBytesPerFile) SealOpenFile();

            if (_openFile == null)
            {
                _openIndex = _nextIndex++;
                _openLines = 0;
                _openBytes = 0;
                // Smallest buffer, so each line goes straight to the OS and survives an app crash.
                _openFile = new FileStream(OpenPath(_openIndex), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1);
            }

            _openFile.Write(line, 0, line.Length);
            _openFile.Flush();
            _openLines++;
            _openBytes += line.Length;
        }

        private void SealOpenFile()
        {
            if (_openFile == null) return;
            _openFile.Flush(true); // fsync
            CloseOpenFile();
            File.Move(OpenPath(_openIndex), SealedPath(_openIndex));
            _sealed.Add(_openIndex);
            DropFilesOverLimit();
        }

        private void DropFilesOverLimit()
        {
            if (_sealed.Count <= MaxFiles) return;
            while (_sealed.Count > MaxFiles) Finish(_sealed.Min);
            WarnAtMostOncePerMinute("More than " + MaxFiles + " files are waiting to be sent. Dropped the oldest.");
        }

        private void DiscardPartialLine()
        {
            if (_openFile == null) return;
            try
            {
                _openFile.SetLength(_openBytes);
            }
            catch (Exception)
            {
                // Reading skips a partial line, so leaving it is safe.
            }
        }

        private FileStream OpenForReading(long index)
        {
            string path = SealedPath(index);
            if (!File.Exists(path)) path = OpenPath(index); // couldn't be renamed
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        }

        private static byte[] ReadAll(FileStream file)
        {
            byte[] data = new byte[file.Length];
            int length = 0;
            while (length < data.Length)
            {
                int read = file.Read(data, length, data.Length - length);
                if (read == 0) throw new EndOfStreamException();
                length += read;
            }
            return data;
        }

        // The cause is often temporary and affects every file, such as running out of file
        // handles. The time limit keeps frequent flushes from dropping the whole queue.
        // A file that can't be deleted either is kept, or the next session could send it after newer ones.
        private void DropUnopenableFile(long index, Exception error)
        {
            bool tooSoon = _sinceUnopenableFile != null && _sinceUnopenableFile.ElapsedMilliseconds < UnopenableFileIntervalMs;
            if (tooSoon || !TryDeleteFile(index))
            {
                WarnAtMostOncePerMinute("Can't open a saved file: " + error.Message);
                return;
            }
            _sinceUnopenableFile = Stopwatch.StartNew();
            _sealed.Remove(index);
            _warn("Dropped a saved file that can't be opened: " + error.Message);
        }

        // Builds the same request body as the PlayerPrefs queue. Skips damaged lines, and
        // anything after the last newline, which is a line that was only partly written.
        private static FileBatch ParseBatch(long index, byte[] data)
        {
            StringBuilder payload = new StringBuilder(data.Length + 2);
            payload.Append('[');
            int count = 0;
            int start = 0;
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] != '\n') continue;
                string line = DecodeLine(data, start, i - start);
                start = i + 1;
                if (line == null || !JsonLineChecker.IsValid(line)) continue;
                if (count > 0) payload.Append(", ");
                payload.Append(line);
                count++;
            }
            payload.Append(']');
            return new FileBatch(index, payload.ToString(), count);
        }

        private static string DecodeLine(byte[] data, int start, int length)
        {
            try
            {
                return ReadEncoding.GetString(data, start, length);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private void Finish(long index)
        {
            _sealed.Remove(index);
            if (!TryDeleteFile(index)) _finished.Add(index);
        }

        private bool TryDeleteFile(long index)
        {
            try
            {
                File.Delete(OpenPath(index));
                File.Delete(SealedPath(index));
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryParseIndex(string name, string suffix, out long index)
        {
            index = 0;
            if (!name.StartsWith(FilePrefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal)) return false;
            int length = name.Length - FilePrefix.Length - suffix.Length;
            return length > 0 && long.TryParse(name.Substring(FilePrefix.Length, length), NumberStyles.None,
                CultureInfo.InvariantCulture, out index);
        }

        private string SealedPath(long index)
        {
            return Path.Combine(_folder, FilePrefix + index.ToString(CultureInfo.InvariantCulture) + SealedSuffix);
        }

        private string OpenPath(long index)
        {
            return Path.Combine(_folder, FilePrefix + index.ToString(CultureInfo.InvariantCulture) + OpenSuffix);
        }

        private void WarnAtMostOncePerMinute(string message)
        {
            if (_sinceLastWarning != null && _sinceLastWarning.ElapsedMilliseconds < WarningIntervalMs) return;
            _sinceLastWarning = Stopwatch.StartNew();
            _warn(message);
        }
    }

    /// <summary>
    /// The payloads of one sealed file, ready to upload.
    /// </summary>
    internal sealed class FileBatch
    {
        internal readonly long Index;
        internal readonly string Payload;
        internal readonly int Count;

        internal FileBatch(long index, string payload, int count)
        {
            Index = index;
            Payload = payload;
            Count = count;
        }
    }
}
