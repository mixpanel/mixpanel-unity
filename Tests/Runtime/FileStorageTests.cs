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
    /// and no damaged or undeletable file can stop the queue from saving and sending.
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
        private bool _success;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Application.temporaryCachePath, "mixpanel-tests-" + Guid.NewGuid().ToString("N"));
            _folder = Path.Combine(_root, "queue");
            Directory.CreateDirectory(_root);
            _warnings = new List<string>();
            _storage = null;
            _batch = null;
            _success = false;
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
            // Not valid JSON, but the PlayerPrefs queue sends them too.
            value["NaN"] = double.NaN;
            value["infinity"] = double.PositiveInfinity;
            value["negative infinity"] = double.NegativeInfinity;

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
        [TestCase("{\"a\":nan}")]
        [TestCase("{\"a\":NaNx}")]
        [TestCase("{\"a\":-NaN}")]
        [TestCase("{\"a\":Inf}")]
        [TestCase("{\"a\":\"\\x\"}")]
        [TestCase("{\"a\":\"\\u12\"}")]
        [TestCase("{\"a\":\"\t\"}")]
        public void LineChecker_RejectsBadSyntax(string line)
        {
            Assert.IsFalse(JsonLineChecker.IsValid(line));
        }

        // 5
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

        // 6
        [Test]
        public void LineChecker_HandlesVeryDeepNesting()
        {
            string open = "{\"a\":" + new string('[', 200000);
            Assert.IsTrue(JsonLineChecker.IsValid(open + new string(']', 200000) + "}"));
            Assert.IsFalse(JsonLineChecker.IsValid(open));
        }

        #endregion

        #region File queue

        // 7
        [Test]
        public void Queue_KeepsOrderAcrossFiles()
        {
            FileQueue queue = NewQueue();
            for (int i = 0; i < 620; i++) queue.Add(Payload(i)); // files 0 to 12

            CollectionAssert.AreEqual(Payloads(0, 620), SendAll(queue));
            CollectionAssert.IsEmpty(Files(), "every sent file is deleted");
        }

        // 8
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

        // 9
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

        // 10
        [Test]
        public void Queue_OpenFileKeepsFillingWhileOlderFilesWait()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 2);
            queue.Add(Payload(2));
            for (int i = 0; i < 3; i++) Assert.AreEqual("[" + Payload(0) + "]", ReadOldest(queue).Payload); // uploads fail
            queue.Add(Payload(3));
            CollectionAssert.AreEqual(new[] { "mpq1-0.jsonl", "mpq1-1.jsonl", "mpq1-2.jsonl.tmp" }, Files());

            CollectionAssert.AreEqual(Payloads(0, 4), SendAll(queue));
        }

        // 11
        [Test]
        public void Queue_DropsTheOldestFilePast100()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 100);
            queue.Add(Payload(100));
            Assert.AreEqual(101, Files().Length, "the open file doesn't count");
            CollectionAssert.IsEmpty(_warnings);

            AddAsFiles(queue, 101, 2); // the first joins payload 100 in the open file
            Assert.AreEqual(100, Files().Length);
            Assert.AreEqual(1, _warnings.Count);
            CollectionAssert.AreEqual(Payloads(2, 101), SendAll(queue));

            // The same for files left from an earlier session.
            for (int i = 0; i < 105; i++) WriteFile("mpq1-" + (1000 + i) + ".jsonl", Payload(i) + "\n");
            CollectionAssert.AreEqual(Payloads(5, 100), SendAll(NewQueue()));
        }

        // 12
        [Test]
        public void Queue_SkipsBadLinesAndSendsTheRest()
        {
            WriteFile("mpq1-0.jsonl", Payload(0) + "\ngarbage\n\n{\"a\":\n" + Payload(1) + "\n{\"cut");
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
            WriteFile("mpq1-0.jsonl", "garbage\n{\"a\":\n");
            WriteFile("mpq1-1.jsonl", "");
            WriteFile("mpq1-2.jsonl", Payload(2) + "\n");
            FileQueue queue = NewQueue();

            Assert.AreEqual("[" + Payload(2) + "]", ReadOldest(queue).Payload);
            CollectionAssert.AreEqual(new[] { "mpq1-2.jsonl" }, Files(), "bad files are deleted without being sent");
        }

        // 14
        [Test]
        public void Queue_FileThatCantBeOpened_IsDroppedAndTheQueueWaitsForTheNextFlush()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 5);
            FileBatch batch;

            using (Lock("mpq1-0.jsonl"))
            using (Lock("mpq1-1.jsonl"))
            using (Lock("mpq1-2.jsonl"))
            {
                Assert.IsFalse(queue.ReadOldest(out batch));
                Assert.IsNull(batch, "the next file isn't sent in the same flush");
                CollectionAssert.AreEqual(new[] { "mpq1-1.jsonl", "mpq1-2.jsonl", "mpq1-3.jsonl", "mpq1-4.jsonl" }, Files());

                for (int i = 0; i < 10; i++) Assert.IsFalse(queue.ReadOldest(out batch));
                Assert.IsNull(batch);
                Assert.AreEqual(4, Files().Length, "frequent flushes don't drop more files");

                queue.UnopenableFileIntervalMs = 0; // as if 30 seconds passed
                Assert.IsFalse(queue.ReadOldest(out batch));
                CollectionAssert.AreEqual(new[] { "mpq1-2.jsonl", "mpq1-3.jsonl", "mpq1-4.jsonl" }, Files());
            }
            CollectionAssert.AreEqual(Payloads(2, 3), SendAll(queue), "a file that can be opened again is sent");
        }

        // 15
        [Test]
        public void Queue_FileThatCantBeOpenedOrDeleted_IsKeptSoTheOrderNeverChanges()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 2);
            FileBatch batch;
            using (Lock("mpq1-0.jsonl"))
            {
                SetPermissions("500", _folder); // files in it can't be deleted
                for (int i = 0; i < 3; i++) Assert.IsFalse(queue.ReadOldest(out batch));
                Assert.IsNull(ReadOldest(queue), "the next file isn't sent first");
                SetPermissions("700", _folder);
            }
            CollectionAssert.AreEqual(Payloads(0, 2), SendAll(queue));
        }

        // 16
        [Test]
        public void Queue_FileThatOpensButCantBeRead_IsDroppedAndTheNextIsSent()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 2);
            File.Delete(PathOf("mpq1-0.jsonl"));
            RunTool("/bin/ln", "-s /dev/zero \"" + PathOf("mpq1-0.jsonl") + "\""); // opens, but has no size to read

            CollectionAssert.AreEqual(Payloads(1, 1), SendAll(queue));
            CollectionAssert.IsEmpty(Files());
            Assert.AreEqual(1, _warnings.Count);
        }

        // 17
        [Test]
        public void Queue_MissingFileDoesntBlockTheNext()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 4);
            File.Delete(PathOf("mpq1-0.jsonl"));
            File.Delete(PathOf("mpq1-1.jsonl"));
            CollectionAssert.AreEqual(Payloads(2, 2), SendAll(queue));
        }

        // 18
        [Test]
        public void Queue_WaitsForALockedFileSoTheOrderNeverChanges()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 3);
            queue.Add(Payload(3));
            SetPermissions("000", PathOf("mpq1-0.jsonl"));

            FileBatch batch;
            for (int i = 0; i < 3; i++)
            {
                Assert.IsFalse(queue.ReadOldest(out batch), "not reported as nothing to send");
                Assert.IsNull(batch, "later files aren't sent first");
            }
            queue.Add(Payload(4));
            Assert.AreEqual(4, Files().Length, "nothing is deleted, and saving still works");

            SetPermissions("600", PathOf("mpq1-0.jsonl"));
            CollectionAssert.AreEqual(Payloads(0, 5), SendAll(queue));
        }

        // 19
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

        // 20
        [Test]
        public void Queue_WhenSavingFails_KeepsPayloadsInMemoryAndSavesThemInOrder()
        {
            BlockFolder(_folder);
            FileQueue queue = NewQueue();
            queue.Add(Payload(0));
            queue.Add(Payload(1));
            FileBatch batch;
            Assert.IsFalse(queue.ReadOldest(out batch), "not reported as nothing to send");
            Assert.IsNull(batch);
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

        // 21
        [Test]
        public void Queue_WhenSavingFails_DropsTheOldestPast500()
        {
            BlockFolder(_folder);
            FileQueue queue = NewQueue();
            for (int i = 0; i < 505; i++) queue.Add(Payload(i));

            File.Delete(_folder);
            CollectionAssert.AreEqual(Payloads(5, 500), SendAll(queue));
        }

        // 22
        [Test]
        public void Queue_SentFileThatCantBeDeletedIsntSentAgain_AndIsDeletedAfterTheNextBatch()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 2);
            FileBatch sent = ReadOldest(queue);

            SetPermissions("500", _folder); // files in it can be read, but not deleted
            queue.Delete(sent);
            FileBatch next = ReadOldest(queue);
            SetPermissions("700", _folder);
            Assert.AreEqual("[" + Payload(1) + "]", next.Payload);

            queue.Save();
            Assert.AreEqual(2, Files().Length, "saving doesn't try again");
            queue.Delete(next);
            CollectionAssert.IsEmpty(Files());
        }

        // 23
        [Test]
        public void Queue_DeleteAllClearsEverything_AndALateDeleteCantRemoveNewData()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 2);
            queue.Add(Payload(2));
            FileBatch inFlight = ReadOldest(queue);

            queue.DeleteAll();
            CollectionAssert.IsEmpty(Files());

            queue.Add(Payload(3));
            queue.Delete(inFlight);
            CollectionAssert.AreEqual(Payloads(3, 1), SendAll(queue));

            BlockFolder(_folder);
            queue.Add(Payload(4)); // waits in memory
            queue.DeleteAll();
            File.Delete(_folder);
            Assert.IsNull(ReadOldest(queue), "memory is cleared too");
        }

        // 24
        [Test]
        public void Queue_DeleteAllThatCantDeleteAFileStillNeverSendsIt()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 2);
            SetPermissions("500", _folder);
            queue.DeleteAll();
            Assert.IsNull(ReadOldest(queue));
            SetPermissions("700", _folder);

            queue.Add(Payload(2));
            CollectionAssert.AreEqual(Payloads(2, 1), SendAll(queue));
            CollectionAssert.IsEmpty(Files(), "deleting is tried again");
        }

        // 25
        [Test]
        public void Queue_DeleteAllAlsoDeletesFilesAnEarlierDeleteAllCouldnt()
        {
            FileQueue queue = NewQueue();
            AddAsFiles(queue, 0, 2);
            SetPermissions("500", _folder);
            queue.DeleteAll();
            SetPermissions("700", _folder);
            Assert.AreEqual(2, Files().Length);

            queue.DeleteAll();
            CollectionAssert.IsEmpty(Files());
            CollectionAssert.IsEmpty(SendAll(NewQueue()), "nothing comes back after a restart");
        }

        #endregion

        #region Storage thread

        // 26
        [UnityTest]
        public IEnumerator Storage_CallsBackOnTheMainThread_WithNullWhenEmpty()
        {
            NewStorage();
            int callbackThread = -1;
            _batch = new FileBatch(0, "", 0);
            _storage.ReadOldestBatch(Events, (success, batch) =>
            {
                _success = success;
                _batch = batch;
                callbackThread = Thread.CurrentThread.ManagedThreadId;
            });
            yield return WaitUntil(() => callbackThread != -1);

            Assert.AreEqual(Thread.CurrentThread.ManagedThreadId, callbackThread);
            Assert.IsNull(_batch);
            Assert.IsTrue(_success);
        }

        // 27
        [UnityTest]
        public IEnumerator Storage_ReadThenDeleteAll_StillReturnsTheFirstBatchOnly()
        {
            NewStorage();
            for (int i = 0; i < 120; i++) _storage.Add(Events, Payload(i));
            FileBatch first = null;
            bool called = false;
            _storage.ReadOldestBatch(Events, (success, batch) =>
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

        // 28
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
            Assert.IsFalse(_success, "not reported as nothing to send");
            yield return Read(People);
            Assert.IsTrue(_success);
            Assert.AreEqual("[" + Payload(2) + "]", _batch.Payload);

            File.Delete(Path.Combine(_folder, "events"));
            _storage.RetrySave();
            yield return Read(Events);
            Assert.AreEqual("[" + Payload(1) + "]", _batch.Payload);
        }

        // 29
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
                _storage.ReadOldestBatch(Events, (success, batch) => { });
                _storage.DeleteBatch(Events, new FileBatch(i, "", 0));
            }
            Assert.IsTrue(blocked.WaitOne(WaitMs), "the thread is blocked");
            Stopwatch time = Stopwatch.StartNew();
            Assert.IsFalse(_storage.SaveNow(100));
            Assert.Less(time.ElapsedMilliseconds, 2000);
            release.Set();
        }

        // 30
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
            Assert.IsFalse(_success);

            NewStorage();
            yield return Read(Events);
            Assert.AreEqual("[" + Payload(1) + "]", _batch.Payload, "the next session sends it");
        }

        // 31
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

        private static FileBatch ReadOldest(FileQueue queue)
        {
            FileBatch batch;
            queue.ReadOldest(out batch);
            return batch;
        }

        // Makes opening the file fail with an IOException. Deleting it still works, except on Windows.
        private FileStream Lock(string name)
        {
            RequireMacOrLinux("Windows can't delete a locked file.");
            return new FileStream(PathOf(name), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        // Reads and deletes batches until none are left, like a flush where every upload succeeds.
        private static List<string> SendAll(FileQueue queue)
        {
            List<string> payloads = new List<string>();
            FileBatch batch;
            while ((batch = ReadOldest(queue)) != null)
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
            if (Environment.UserName == "root") Assert.Ignore("File permissions don't apply to root.");
            RunTool("/bin/chmod", mode + " \"" + path + "\"");
        }

        private static void RequireMacOrLinux(string reason)
        {
            bool supported = Application.platform == RuntimePlatform.OSXEditor || Application.platform == RuntimePlatform.OSXPlayer
                || Application.platform == RuntimePlatform.LinuxEditor || Application.platform == RuntimePlatform.LinuxPlayer;
            if (!supported) Assert.Ignore(reason);
        }

        private static void RunTool(string tool, string arguments)
        {
            RequireMacOrLinux("Needs " + tool + ".");
            using (Process process = Process.Start(tool, arguments))
            {
                process.WaitForExit();
                Assert.AreEqual(0, process.ExitCode, tool + " failed");
            }
        }

        private IEnumerator Read(MixpanelStorage.FlushType flushType)
        {
            bool called = false;
            _storage.ReadOldestBatch(flushType, (success, batch) =>
            {
                _success = success;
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
