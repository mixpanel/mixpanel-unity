using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace mixpanel
{
    /// <summary>
    /// Saves unsent events and People updates to files on one background thread, so the main
    /// thread never waits on the disk. Work runs in the order it's called.
    /// Only SaveNow and Stop make the caller wait, up to their time limit.
    /// The thread never calls Unity APIs, except through the warn callback.
    /// </summary>
    internal sealed class FileStorage
    {
        private readonly FileQueue _events;
        private readonly FileQueue _people;
        private readonly SynchronizationContext _mainThread;
        private readonly Action<string> _warn;
        private readonly Thread _thread;

        // The fields below are guarded by lock (_work).
        private readonly Queue<Action> _work = new Queue<Action>();
        private bool _stopping;
        private bool _abandoned;

        /// <param name="folder">Holds the events and people folders. Created if it's missing.</param>
        /// <param name="mainThread">Where ReadOldestBatch callbacks run.</param>
        /// <param name="warn">Logs a warning. Called on the storage thread.</param>
        internal FileStorage(string folder, SynchronizationContext mainThread, Action<string> warn)
        {
            if (mainThread == null) throw new ArgumentNullException("mainThread");
            // A failing log handler must not interrupt the queues.
            _warn = message =>
            {
                try
                {
                    warn(message);
                }
                catch (Exception)
                {
                }
            };
            _events = new FileQueue(Path.Combine(folder, "events"), _warn);
            _people = new FileQueue(Path.Combine(folder, "people"), _warn);
            _mainThread = mainThread;

            RetrySave(); // finds the files left from the last session
            _thread = new Thread(Run) { Name = "Mixpanel storage", IsBackground = true };
            _thread.Start();
        }

        internal void Add(MixpanelStorage.FlushType flushType, string json)
        {
            Enqueue(() => QueueFor(flushType).Add(json));
        }

        /// <summary>
        /// Tries again to save payloads that are waiting in memory. Add and ReadOldestBatch do
        /// this too, so it's only needed when neither is called, such as on resume.
        /// </summary>
        internal void RetrySave()
        {
            Enqueue(() =>
            {
                _events.Save();
                _people.Save();
            });
        }

        /// <summary>
        /// Reads the oldest batch, then calls back on the main thread. The batch is null when
        /// there's nothing to send, or, if the bool is false, when some payloads are left that
        /// can't be saved or read now. A batch stays on disk until DeleteBatch.
        /// </summary>
        internal void ReadOldestBatch(MixpanelStorage.FlushType flushType, Action<bool, FileBatch> callback)
        {
            bool queued = Enqueue(() =>
            {
                bool success = false;
                FileBatch batch = null;
                try
                {
                    success = QueueFor(flushType).ReadOldest(out batch);
                }
                finally
                {
                    // Always call back, so a flush can't get stuck waiting.
                    _mainThread.Post(_ => callback(success, batch), null);
                }
            });
            if (!queued) _mainThread.Post(_ => callback(false, null), null);
        }

        internal void DeleteBatch(MixpanelStorage.FlushType flushType, FileBatch batch)
        {
            Enqueue(() => QueueFor(flushType).Delete(batch));
        }

        /// <summary>
        /// Deletes both queues. Payloads added after this call are kept.
        /// </summary>
        internal void DeleteAll()
        {
            Enqueue(() =>
            {
                _events.DeleteAll();
                _people.DeleteAll();
            });
        }

        /// <summary>
        /// Waits until everything added so far is saved and fsynced, up to the time limit.
        /// Returns false if the limit was hit or a save failed.
        /// </summary>
        internal bool SaveNow(int timeoutMs)
        {
            bool saved = false;
            // Not disposed: the thread may still set it after a timeout, and it holds no native
            // handle as long as WaitHandle isn't used.
            ManualResetEventSlim done = new ManualResetEventSlim(false);
            bool queued = Enqueue(() =>
            {
                try
                {
                    saved = SaveAndSealBoth();
                }
                finally
                {
                    done.Set();
                }
            });
            return queued && done.Wait(timeoutMs) && saved;
        }

        /// <summary>
        /// Finishes the work already queued, saves, and ends the thread. If the time limit is
        /// hit, the thread ends after its current step and the rest is lost. Returns false then.
        /// </summary>
        internal bool Stop(int timeoutMs)
        {
            lock (_work)
            {
                if (!_stopping) _work.Enqueue(() => SaveAndSealBoth());
                _stopping = true;
                Monitor.Pulse(_work);
            }
            if (_thread.Join(timeoutMs)) return true;
            lock (_work)
            {
                _abandoned = true;
            }
            return false;
        }

        private bool SaveAndSealBoth()
        {
            bool eventsSaved = _events.SaveAndSeal();
            bool peopleSaved = _people.SaveAndSeal();
            return eventsSaved && peopleSaved;
        }

        private FileQueue QueueFor(MixpanelStorage.FlushType flushType)
        {
            return flushType == MixpanelStorage.FlushType.EVENTS ? _events : _people;
        }

        private bool Enqueue(Action work)
        {
            lock (_work)
            {
                if (_stopping) return false;
                _work.Enqueue(work);
                Monitor.Pulse(_work);
                return true;
            }
        }

        private void Run()
        {
            Action work;
            while ((work = WaitForWork()) != null)
            {
                try
                {
                    work();
                }
                catch (Exception e)
                {
                    _warn("File storage error: " + e);
                }
            }
            // Only still open if Stop hit its time limit. The next session needs to seal them.
            _events.CloseOpenFile();
            _people.CloseOpenFile();
        }

        // Returns null when the thread should end.
        private Action WaitForWork()
        {
            lock (_work)
            {
                while (_work.Count == 0 && !_stopping) Monitor.Wait(_work);
                return _work.Count == 0 || _abandoned ? null : _work.Dequeue();
            }
        }
    }
}
