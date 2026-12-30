using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace mixpanel
{
    /// <summary>
    /// Tests for the file-based queue (SDK-774): payloads stay in order and survive a restart,
    /// and no damaged, locked or undeletable file can stop the queue from saving and sending.
    /// Each test uses its own temporary folder. Nothing goes over the network.
    /// </summary>
    public class FileStorageTests
    {
        private const MixpanelStorage.FlushType Events = MixpanelStorage.FlushType.EVENTS;
        private const MixpanelStorage.FlushType People = MixpanelStorage.FlushType.PEOPLE;
        private const int WaitMs = 5000;

        private string _root;
        private string _folder;
        private List<string> _warnings;
        private FileStorage _storage;
        private FileBatch _batch;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Application.temporaryCachePath, "mixpanel-tests-" + Guid.NewGuid().ToString("N"));
            _folder = Path.Combine(_root, "queue");
            Directory.CreateDirectory(_root);
            _warnings = new List<string>();
            _storage = null;
            _batch = null;
        }

        [TearDown]
        public void TearDown()
        {
            if (_storage != null) _storage.Stop(WaitMs);
            Directory.Delete(_root, true);
        }

        #region Line checker

        // 1
        [TestCase("{}")]
        [TestCase(" { } \r")]
        [TestCase("{\"a\":[]}")]
        [TestCase("{\"a\": [1, {\"b\": null}, [true, false]], \"c\": {\"d\": \"\"}}")]
        [TestCase("{\"a\": \"\\\" \\\\ \\/ \\b \\f \\n \\r \\t \\u00e9\"}")]
        [TestCase("{\"é\": \"日本語 😀\"}")]
        [TestCase("{\"a\": [0, -0, 12, -1.5, 0.1, 1E+20, 1e-7, 2e5]}")]
        public void LineChecker_AcceptsValidObjects(string line)
        {
            Assert.IsTrue(JsonLineChecker.IsValid(line));
        }

        // 2
        [Test]
        public void LineChecker_AcceptsEverythingValueWrites()
        {
            StringBuilder everyChar = new StringBuilder();
            for (int c = 0; c <= char.MaxValue; c++) everyChar.Append((char)c);

            Value value = new Value();
            value["string " + everyChar] = everyChar.ToString();
            value["bool"] = true;
            value["int"] = -42;
            value["max"] = double.MaxValue;
            value["min"] = double.MinValue;
            value["tiny"] = double.Epsilon;
            value["fraction"] = 0.1f;
            value["date"] = DateTime.UtcNow;
            value["vector"] = new Vector3(1.5f, -2f, 0f);
            value["color"] = Color.red;
            value["list"] = new List<string> { "a", "b" };
            value["null"] = Value.Null;
            value["empty"] = new Value();

            Assert.IsTrue(JsonLineChecker.IsValid(value.ToString()));
        }

        // 3
        [Test]
        public void LineChecker_RejectsALineCutOffAnywhere()
        {
            const string line = "{\"a\": [1, {\"b\": \"x\\\"\\u00e9\"}], \"c\": -1.5E+20, \"d\": null}";
            Assert.IsTrue(JsonLineChecker.IsValid(line));
            for (int length = 0; length < line.Length; length++)
            {
                Assert.IsFalse(JsonLineChecker.IsValid(line.Substring(0, length)), "cut at " + length);
            }
        }

        // 4
        [TestCase(double.NaN)]
        [TestCase(double.PositiveInfinity)]
        [TestCase(double.NegativeInfinity)]
        public void LineChecker_RejectsNaNAndInfinity(double number)
        {
            Value value = new Value();
            value["a"] = number;
            Assert.IsFalse(JsonLineChecker.IsValid(value.ToString()));
        }

        // 5
        [TestCase("{\"a\":[1:2]}")]
        [TestCase("{\"a\":1,}")]
        [TestCase("{\"a\":[1,]}")]
        [TestCase("{,}")]
        [TestCase("{\"a\":1 \"b\":2}")]
        [TestCase("{\"a\" 1}")]
        [TestCase("{\"a\"}")]
        [TestCase("{\"a\":}")]
        [TestCase("{\"a\":1]")]
        [TestCase("{\"a\":[1}")]
        [TestCase("{a:1}")]
        [TestCase("{'a':1}")]
        [TestCase("{\"a\":True}")]
        [TestCase("{\"a\":01}")]
        [TestCase("{\"a\":1.}")]
        [TestCase("{\"a\":.5}")]
        [TestCase("{\"a\":+1}")]
        [TestCase("{\"a\":-}")]
        [TestCase("{\"a\":1e}")]
        [TestCase("{\"a\":0x1}")]
        [TestCase("{\"a\":\"\\x\"}")]
        [TestCase("{\"a\":\"\\u12\"}")]
        [TestCase("{\"a\":\"\t\"}")]
        public void LineChecker_RejectsBadSyntax(string line)
        {
            Assert.IsFalse(JsonLineChecker.IsValid(line));
        }

        // 6
        [Test]
        public void LineChecker_RejectsAnythingButOneObject()
        {
            string[] lines =
            {
                "", " ", "5", "null", "\"a\"", "[]", "[{\"a\":1}]", // not an object
                "{\"a\":1}{\"b\":2}", "{\"a\":1}}", "{\"a\":1} x", // more than one, or extra text
                "}}xx", "garbage", "\0\0\0\0", "{\"a\":1}\0", "\ufeff{\"a\":1}" // damaged
            };
            foreach (string line in lines) Assert.IsFalse(JsonLineChecker.IsValid(line), "'" + line + "'");
        }

        // 7
        [Test]
        public void LineChecker_HandlesVeryDeepNesting()
        {
            string open = "{\"a\":" + new string('[', 200000);
            Assert.IsTrue(JsonLineChecker.IsValid(open + new string(']', 200000) + "}"));
            Assert.IsFalse(JsonLineChecker.IsValid(open));
        }

        #endregion

        #region File queue

        // 8
        [Test]
        public void Queue_KeepsOrderAcrossFiles()
        {
            FileQueue queue = NewQueue();
            for (int i = 0; i < 620; i++) queue.Add(Payload(i)); // files 0 to 12

            CollectionAssert.AreEqual(Payloads(0, 620), SendAll(queue));
            CollectionAssert.IsEmpty(Files(), "every sent file is deleted");
        }

        // 9
        [Test]
        public void Queue_SealsAFileAt50LinesOr1MB()
        {
            FileQueue queue = NewQueue();
            for (int i = 0; i < 49; i++) queue.Add(Payload(i));
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl.tmp" }, Files());
            queue.Add(Payload(49));
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl" }, Files());

            // Two payloads that don't fit in one file together.
            string big = "{\"a\": \"" + new string('x', FileQueue.MaxBytesPerFile / 2) + "\"}";
            queue.Add(big);
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl", "mpq1-1.jsonl.tmp" }, Files());
            queue.Add(big);
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl", "mpq1-1.jsonl", "mpq1-2.jsonl.tmp" }, Files());

            // A payload over the limit gets a file of its own, and is still sent.
            string tooBig = "{\"a\": \"" + new string('x', FileQueue.MaxBytesPerFile) + "\"}";
            queue.Add(tooBig);
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl", "mpq1-1.jsonl", "mpq1-2.jsonl", "mpq1-3.jsonl" }, Files());
            CollectionAssert.AreEqual(Payloads(0, 50).Concat(new[] { big, big, tooBig }), SendAll(queue));
        }

        // 11
        [Test]
        public void Queue_SendsTheLeftoverFileAfterARestart()
        {
            FileQueue crashed = NewQueue();
            for (int i = 0; i < 60; i++) crashed.Add(Payload(i));
            crashed.CloseOpenFile(); // what the OS does when the app is killed
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl", "mpq1-1.jsonl.tmp" }, Files());

            FileQueue queue = NewQueue();
            queue.Add(Payload(60));
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl", "mpq1-1.jsonl", "mpq1-2.jsonl.tmp" }, Files());
            CollectionAssert.AreEqual(Payloads(0, 61), SendAll(queue));
        }

        // 12
        [Test]
        public void Queue_SkipsBadLinesAndSendsTheRest()
        {
            WriteFile("mpq1-0.jsonl", Payload(0) + "\ngarbage\n{\"a\": NaN}\n\n{\"a\":\n" + Payload(1) + "\n{\"cut");
            using (FileStream file = new FileStream(PathOf("mpq1-1.jsonl"), FileMode.Create))
            {
                byte[] invalidUtf8 = { (byte)'{', (byte)'"', 0xff, (byte)'"', (byte)':', (byte)'1', (byte)'}', (byte)'\n' };
                byte[] good = Encoding.UTF8.GetBytes(Payload(2) + "\n");
                file.Write(invalidUtf8, 0, invalidUtf8.Length);
                file.Write(good, 0, good.Length);
            }

            CollectionAssert.AreEqual(Payloads(0, 3), SendAll(NewQueue()));
        }

        // 13
        [Test]
        public void Queue_DeletesAFileWithOnlyBadLines()
        {
            WriteFile("mpq1-0.jsonl", "garbage\n{\"a\": NaN}\n");
            WriteFile("mpq1-1.jsonl", "");
            WriteFile("mpq1-2.jsonl", Payload(2) + "\n");
            FileQueue queue = NewQueue();

            Assert.AreEqual("[" + Payload(2) + "]", queue.ReadOldest().Payload);
            CollectionAssert.AreEqual(new[] { "mpq1-2.jsonl" }, Files(), "bad files are deleted without being sent");
        }

        // 14
        [Test]
        public void Queue_DropsAFileThatCantBeReadAndSendsTheNext()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 2);

            // An exclusive lock makes every read fail with an IOException.
            using (new FileStream(PathOf("mpq1-0.jsonl"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.AreEqual("[" + Payload(1) + "]", queue.ReadOldest().Payload);
            }
            Assert.AreEqual(1, _warnings.Count);
            CollectionAssert.AreEqual(Payloads(1, 1), SendAll(queue), "the dropped file isn't sent later");
        }

        // 15
        [Test]
        public void Queue_LockedFileDoesntBlockTheNextAndIsSentLater()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 3);
            SetPermissions("000", PathOf("mpq1-0.jsonl"));

            CollectionAssert.AreEqual(Payloads(1, 2), SendAll(queue));
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl" }, Files(), "the locked file is kept");

            SetPermissions("600", PathOf("mpq1-0.jsonl"));
            CollectionAssert.AreEqual(Payloads(0, 1), SendAll(queue));
        }

        // 16
        [Test]
        public void Queue_LeftoverFileThatCantBeSealedDoesntBlockSavingOrSending()
        {
            WriteFile("mpq1-0.jsonl.tmp", Payload(0) + "\n");
            SetPermissions("400", PathOf("mpq1-0.jsonl.tmp")); // readable, but can't be opened to fsync
            FileQueue queue = NewQueue();

            queue.Add(Payload(1));
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl.tmp", "mpq1-1.jsonl.tmp" }, Files());
            CollectionAssert.AreEqual(Payloads(0, 2), SendAll(queue));
            CollectionAssert.IsEmpty(Files());
        }

        // 17
        [Test]
        public void Queue_WhenSavingFails_KeepsPayloadsInMemoryAndSavesThemInOrder()
        {
            BlockFolder(_folder);
            FileQueue queue = NewQueue();
            queue.Add(Payload(0));
            queue.Add(Payload(1));
            Assert.IsNull(queue.ReadOldest());
            Assert.AreEqual(1, _warnings.Count, "warns at most once a minute");

            File.Delete(_folder);
            queue.Add(Payload(2));
            Assert.AreEqual(3, File.ReadAllLines(PathOf("mpq1-0.jsonl.tmp")).Length, "saved by the next Add");
            CollectionAssert.AreEqual(Payloads(0, 3), SendAll(queue));

            // The same when it fails partway through a session.
            Directory.Delete(_folder);
            queue.Add(Payload(3));
            queue.Add(Payload(4));
            CollectionAssert.AreEqual(Payloads(3, 2), SendAll(queue));
        }

        // 18
        [Test]
        public void Queue_WhenSavingFails_DropsTheOldestPast1000()
        {
            BlockFolder(_folder);
            FileQueue queue = NewQueue();
            for (int i = 0; i < 1005; i++) queue.Add(Payload(i));

            File.Delete(_folder);
            CollectionAssert.AreEqual(Payloads(5, 1000), SendAll(queue));
        }

        // 19
        [Test]
        public void Queue_SentFileThatCantBeDeletedIsntSentAgain()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 2);
            FileBatch sent = queue.ReadOldest();

            SetPermissions("500", _folder); // files in it can be read, but not deleted
            queue.Delete(sent);
            FileBatch next = queue.ReadOldest();
            SetPermissions("700", _folder);

            Assert.AreEqual("[" + Payload(1) + "]", next.Payload);
            queue.Delete(next);
            CollectionAssert.IsEmpty(Files(), "deleting is tried again");
        }

        // 20
        [Test]
        public void Queue_DeleteAllClearsEverything_AndALateDeleteCantRemoveNewData()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 2);
            queue.Add(Payload(2));
            FileBatch inFlight = queue.ReadOldest();

            queue.DeleteAll();
            CollectionAssert.IsEmpty(Files());

            queue.Add(Payload(3));
            queue.Delete(inFlight);
            CollectionAssert.AreEqual(Payloads(3, 1), SendAll(queue));

            BlockFolder(_folder);
            queue.Add(Payload(4)); // waits in memory
            queue.DeleteAll();
            File.Delete(_folder);
            Assert.IsNull(queue.ReadOldest(), "memory is cleared too");
        }

        // 21
        [Test]
        public void Queue_DeleteAllThatCantDeleteAFileStillNeverSendsIt()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 2);
            SetPermissions("500", _folder);
            queue.DeleteAll();
            Assert.IsNull(queue.ReadOldest());
            SetPermissions("700", _folder);

            queue.Add(Payload(2));
            CollectionAssert.AreEqual(Payloads(2, 1), SendAll(queue));
            CollectionAssert.IsEmpty(Files(), "deleting is tried again");
        }

        #endregion

        #region Storage thread

        // 22
        [UnityTest]
        public IEnumerator Storage_CallsBackOnTheMainThread_WithNullWhenEmpty()
        {
            NewStorage();
            int callbackThread = -1;
            _batch = new FileBatch(0, "", 0);
            _storage.ReadOldestBatch(Events, batch =>
            {
                _batch = batch;
                callbackThread = Thread.CurrentThread.ManagedThreadId;
            });
            yield return WaitUntil(() => callbackThread != -1);

            Assert.AreEqual(Thread.CurrentThread.ManagedThreadId, callbackThread);
            Assert.IsNull(_batch);
        }

        // 23
        [UnityTest]
        public IEnumerator Storage_ReadThenDeleteAll_StillReturnsTheFirstBatchOnly()
        {
            NewStorage();
            for (int i = 0; i < 120; i++) _storage.Add(Events, Payload(i));
            FileBatch first = null;
            bool called = false;
            _storage.ReadOldestBatch(Events, batch =>
            {
                first = batch;
                called = true;
            });
            _storage.DeleteAll();
            yield return WaitUntil(() => called);
            Assert.AreEqual("[" + string.Join(", ", Payloads(0, 50)) + "]", first.Payload);

            _storage.DeleteBatch(Events, first);
            yield return Read(Events);
            Assert.IsNull(_batch);
        }

        // 24
        [UnityTest]
        public IEnumerator Storage_EventsAndPeopleAreSeparate_AndOneFailingDoesntBlockTheOther()
        {
            Directory.CreateDirectory(_folder);
            BlockFolder(Path.Combine(_folder, "events"));
            NewStorage();
            _storage.Add(Events, Payload(1));
            _storage.Add(People, Payload(2));

            yield return Read(Events);
            Assert.IsNull(_batch);
            yield return Read(People);
            Assert.AreEqual("[" + Payload(2) + "]", _batch.Payload);

            File.Delete(Path.Combine(_folder, "events"));
            _storage.RetrySave();
            yield return Read(Events);
            Assert.AreEqual("[" + Payload(1) + "]", _batch.Payload);
        }

        // 25
        [Test]
        public void Storage_SaveNowSavesEverything_AndGivesUpAtItsTimeLimit()
        {
            ManualResetEvent blocked = new ManualResetEvent(false);
            ManualResetEvent release = new ManualResetEvent(false);
            NewStorage(_ =>
            {
                blocked.Set();
                release.WaitOne(WaitMs);
            });
            for (int i = 0; i < 60; i++) _storage.Add(Events, Payload(i));
            _storage.Add(People, Payload(0));

            Assert.IsTrue(_storage.SaveNow(WaitMs));
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl", "mpq1-1.jsonl" }, Files("events"));
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl" }, Files("people"));

            // Reading a file with no valid lines logs a warning, which blocks the thread here.
            _storage.Add(Events, "garbage");
            for (int i = 0; i < 3; i++)
            {
                _storage.ReadOldestBatch(Events, batch => { });
                _storage.DeleteBatch(Events, new FileBatch(i, "", 0));
            }
            Assert.IsTrue(blocked.WaitOne(WaitMs), "the thread is blocked");
            Stopwatch time = Stopwatch.StartNew();
            Assert.IsFalse(_storage.SaveNow(100));
            Assert.Less(time.ElapsedMilliseconds, 2000);
            release.Set();
        }

        // 26
        [UnityTest]
        public IEnumerator Storage_StopSaves_AndAReadAfterStopStillCallsBack()
        {
            NewStorage();
            _storage.Add(Events, Payload(1));
            Assert.IsTrue(_storage.Stop(WaitMs));
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl" }, Files("events"));

            _batch = new FileBatch(0, "", 0);
            yield return Read(Events);
            Assert.IsNull(_batch);

            NewStorage();
            yield return Read(Events);
            Assert.AreEqual("[" + Payload(1) + "]", _batch.Payload, "the next session sends it");
        }

        // 27
        [UnityTest]
        public IEnumerator Storage_FailingLogHandlerDoesntStopTheQueue()
        {
            Directory.CreateDirectory(Path.Combine(_folder, "events"));
            File.WriteAllText(Path.Combine(_folder, "events", "mpq1-0.jsonl"), "garbage\n");
            bool warned = false;
            NewStorage(_ =>
            {
                warned = true;
                throw new InvalidOperationException("Simulated log handler failure");
            });
            _storage.Add(Events, Payload(1));

            yield return Read(Events);
            Assert.IsTrue(warned);
            Assert.AreEqual("[" + Payload(1) + "]", _batch.Payload);
        }

        #endregion

        #region Helpers

        private static string Payload(int i)
        {
            return "{\"i\": " + i + "}";
        }

        private static string[] Payloads(int first, int count)
        {
            return Enumerable.Range(first, count).Select(Payload).ToArray();
        }

        private FileQueue NewQueue()
        {
            return new FileQueue(_folder, _warnings.Add);
        }

        private void NewStorage(Action<string> warn = null)
        {
            _storage = new FileStorage(_folder, SynchronizationContext.Current, warn ?? (_ => { }));
        }

        // One payload per file.
        private static void AddAsFiles(FileQueue queue, int first, int count)
        {
            foreach (string payload in Payloads(first, count))
            {
                queue.Add(payload);
                queue.SaveAndSeal();
            }
        }

        // Reads and deletes batches until none are left, like a flush where every upload succeeds.
        private static List<string> SendAll(FileQueue queue)
        {
            List<string> payloads = new List<string>();
            FileBatch batch;
            while ((batch = queue.ReadOldest()) != null)
            {
                string[] lines = batch.Payload.Substring(1, batch.Payload.Length - 2).Split(new[] { ", " }, StringSplitOptions.None);
                Assert.AreEqual(batch.Count, lines.Length);
                payloads.AddRange(lines);
                queue.Delete(batch);
                Assert.Less(payloads.Count, 10000, "a batch is being sent again");
            }
            return payloads;
        }

        private string PathOf(string name)
        {
            return Path.Combine(_folder, name);
        }

        private void WriteFile(string name, string contents)
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllText(PathOf(name), contents);
        }

        private string[] Files(string subfolder = "")
        {
            return Directory.GetFiles(Path.Combine(_folder, subfolder)).Select(Path.GetFileName)
                .OrderBy(name => name, StringComparer.Ordinal).ToArray();
        }

        // A file where the folder should be makes every save fail.
        private static void BlockFolder(string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            File.WriteAllText(path, "");
        }

        private static void SetPermissions(string mode, string path)
        {
            bool supported = Application.platform == RuntimePlatform.OSXEditor || Application.platform == RuntimePlatform.OSXPlayer
                || Application.platform == RuntimePlatform.LinuxEditor || Application.platform == RuntimePlatform.LinuxPlayer;
            if (!supported) Assert.Ignore("Needs chmod.");
            if (Environment.UserName == "root") Assert.Ignore("File permissions don't apply to root.");
            using (Process chmod = Process.Start("/bin/chmod", mode + " \"" + path + "\""))
            {
                chmod.WaitForExit();
                Assert.AreEqual(0, chmod.ExitCode, "chmod failed");
            }
        }

        private IEnumerator Read(MixpanelStorage.FlushType flushType)
        {
            bool called = false;
            _storage.ReadOldestBatch(flushType, batch =>
            {
                _batch = batch;
                called = true;
            });
            yield return WaitUntil(() => called);
        }

        private static IEnumerator WaitUntil(Func<bool> condition)
        {
            Stopwatch time = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.Less(time.ElapsedMilliseconds, WaitMs, "timed out");
                yield return null;
            }
        }

        #endregion
    }
}
