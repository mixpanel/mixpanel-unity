using System.Collections;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace mixpanel
{
    /// <summary>
    /// PlayMode tests for storage write failures (SDK-347): on WebGL, PlayerPrefs throws once its
    /// ~1 MB quota is full. Public API calls must not throw into game code, the values set this
    /// session must stay in memory, and the event queue must stay consistent.
    /// </summary>
    public class MixpanelStorageFailureTests
    {
        private const string DistinctIdKey = "Mixpanel.DistinctId";
        private const string IsTrackingKey = "Mixpanel.IsTracking";
        private const string EventIdKey = "EventAutoIncrementingID";

        private FaultyPreferences _prefs;
        private MonoBehaviour _controller;
        private string _savedTrackUrl;
        private string _savedEngageUrl;
        private int _savedMaxQueueSize;
        private int _savedMaxQueueBytes;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            MonoBehaviour existing = SdkInternals.Instance;
            if (existing != null)
            {
                existing.StopAllCoroutines();
                Object.Destroy(existing.gameObject);
                yield return null;
            }

            _prefs = new FaultyPreferences();
            MixpanelStorage.SetPreferencesSource(_prefs);
            ForgetCachedStorage();

            // Reset() calls Flush(); its queues are empty then, but never let a test reach the real API.
            _savedTrackUrl = SdkInternals.TrackUrl;
            _savedEngageUrl = SdkInternals.EngageUrl;
            SdkInternals.TrackUrl = "http://127.0.0.1:9/track/?ip=1";
            SdkInternals.EngageUrl = "http://127.0.0.1:9/engage/?ip=1";

            _savedMaxQueueSize = Config.MaxQueueSize;
            Config.MaxQueueSize = 0;
            _savedMaxQueueBytes = Config.MaxQueueBytes;
            Config.MaxQueueBytes = 0;

            _controller = SdkInternals.CreateControllerWithoutFlushLoop();
            yield return null; // let Start() run
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (_controller != null)
            {
                _controller.StopAllCoroutines();
                Object.Destroy(_controller.gameObject);
                yield return null;
            }
            SdkInternals.TrackUrl = _savedTrackUrl;
            SdkInternals.EngageUrl = _savedEngageUrl;
            Config.MaxQueueSize = _savedMaxQueueSize;
            Config.MaxQueueBytes = _savedMaxQueueBytes;
            MixpanelStorage.SetPreferencesSource(new PlayerPreferences());
            ForgetCachedStorage(); // so this test's identity and properties don't leak into real PlayerPrefs
        }

        // 1 — the WebGL case from the issue: the queue write is what overflows.
        [UnityTest]
        public IEnumerator Track_WhenQueueWriteFails_DoesNotThrowAndNextTrackIsQueued()
        {
            Mixpanel.Identify("user-1");
            Mixpanel.Register("plan", "pro");
            int idBefore = _prefs.GetInt(EventIdKey);

            _prefs.Fault = (operation, key) => operation == "SetString" && FaultyPreferences.IsTrackingKey(key);
            LogAssert.Expect(LogType.Warning, new Regex(@"\[Mixpanel\] Couldn't write Event\d+: .*Simulated storage failure"));
            Assert.DoesNotThrow(() => Mixpanel.Track("Dropped"));

            Assert.IsFalse(_prefs.HasStored("Dropped"), "nothing stored");
            Assert.AreEqual(idBefore, _prefs.GetInt(EventIdKey), "ID not advanced past an empty slot");

            _prefs.Fault = (operation, key) => false;
            Mixpanel.Track("Kept");

            Assert.AreEqual(idBefore + 1, _prefs.GetInt(EventIdKey));
            string kept = _prefs.StoredPayloads.Single(p => p.Contains("\"Kept\""));
            StringAssert.Contains("\"user-1\"", kept, "distinct_id still attached");
            StringAssert.Contains("\"pro\"", kept, "super property still attached");
            yield return null;
        }

        // 2 — every identity/property write fails; memory must still drive the events.
        [UnityTest]
        public IEnumerator IdentityAndPropertyWrites_WhenStorageFails_DoNotThrowAndStayInMemory()
        {
            _prefs.Fault = (operation, key) =>
                (operation == "SetString" || operation == "SetInt") && !FaultyPreferences.IsTrackingKey(key) && key != EventIdKey;

            Assert.DoesNotThrow(() =>
            {
                Mixpanel.Identify("user-2");
                Mixpanel.Register("plan", "free");
                Mixpanel.RegisterOnce("first_seen", "today");
                Mixpanel.StartTimedEvent("Level");
            });

            Assert.AreEqual("user-2", Mixpanel.DistinctId);
            Assert.AreEqual("free", (string)MixpanelStorage.SuperProperties["plan"]);
            Assert.AreEqual("today", (string)MixpanelStorage.OnceProperties["first_seen"]);
            Assert.IsTrue(MixpanelStorage.TimedEvents.ContainsKey("Level"));
            Assert.IsFalse(_prefs.HasKey("Mixpanel.SuperProperties"), "the write really failed");

            Assert.DoesNotThrow(() => Mixpanel.Track("Level")); // also rewrites TimedEvents, which fails

            string level = _prefs.StoredPayloads.Single(p => p.Contains("\"Level\""));
            StringAssert.Contains("\"user-2\"", level);
            StringAssert.Contains("\"free\"", level);
            StringAssert.Contains("\"today\"", level);
            StringAssert.Contains("\"$duration\"", level);
            Assert.IsFalse(MixpanelStorage.TimedEvents.ContainsKey("Level"), "timer consumed in memory");
            yield return null;
        }

        // 3
        [UnityTest]
        public IEnumerator PeopleSet_WhenQueueWriteFails_DoesNotThrow()
        {
            _prefs.Fault = (operation, key) => operation == "SetString" && FaultyPreferences.IsTrackingKey(key);
            LogAssert.Expect(LogType.Warning, new Regex(@"\[Mixpanel\] Couldn't write People\d+"));

            Assert.DoesNotThrow(() => Mixpanel.People.Set("plan", "pro"));

            Assert.IsEmpty(_prefs.StoredPayloads.ToList());
            Assert.AreEqual(0, _prefs.GetInt("PeopleAutoIncrementingID"));
            yield return null;
        }

        // 4 — the payload is written but the ID is not: the payload must not be silently
        // overwritten by the next Track, so it is removed and dropped instead.
        [UnityTest]
        public IEnumerator Track_WhenOnlyIdWriteFails_RemovesPayloadSoNextTrackDoesNotOverwriteIt()
        {
            Mixpanel.Identify("user-3");
            int idBefore = _prefs.GetInt(EventIdKey);

            _prefs.Fault = (operation, key) => operation == "SetInt" && key == EventIdKey;
            LogAssert.Expect(LogType.Warning, new Regex(@"\[Mixpanel\] Couldn't write EventAutoIncrementingID"));
            Assert.DoesNotThrow(() => Mixpanel.Track("A"));

            Assert.IsFalse(_prefs.HasStored("A"), "orphaned payload removed");
            Assert.AreEqual(idBefore, _prefs.GetInt(EventIdKey));

            _prefs.Fault = (operation, key) => false;
            Mixpanel.Track("B");
            Mixpanel.Track("C");

            Assert.AreEqual(idBefore + 2, _prefs.GetInt(EventIdKey));
            Assert.IsTrue(_prefs.HasStored("B") && _prefs.HasStored("C"), "both queued in their own slots");
            yield return null;
        }

        // 5 — IsTracking is re-read from storage on every get; a failed opt-out must still hold.
        [UnityTest]
        public IEnumerator OptOut_WhenWriteFails_StaysOptedOutForTheSession()
        {
            MixpanelStorage.IsTracking = true;
            Assert.AreEqual(1, _prefs.GetInt(IsTrackingKey));

            _prefs.Fault = (operation, key) => operation == "SetInt" && key == IsTrackingKey;
            LogAssert.Expect(LogType.Warning, new Regex(@"\[Mixpanel\] Couldn't write Mixpanel\.IsTracking"));
            Assert.DoesNotThrow(() => MixpanelStorage.IsTracking = false);

            Assert.AreEqual(1, _prefs.GetInt(IsTrackingKey), "the write really failed");
            Assert.IsFalse(MixpanelStorage.IsTracking, "memory wins over the stale stored value");
            Mixpanel.Track("WhileOptedOut");
            Assert.IsFalse(_prefs.HasStored("WhileOptedOut"));

            _prefs.Fault = (operation, key) => false;
            MixpanelStorage.IsTracking = true;
            Assert.IsTrue(MixpanelStorage.IsTracking);
            Assert.AreEqual(1, _prefs.GetInt(IsTrackingKey));
            yield return null;
        }

        // 6 — Reset sets distinct_id to "" so a new one is generated; if that write fails the
        // old stored ID must not come back.
        [UnityTest]
        public IEnumerator Reset_WhenDistinctIdWriteFails_DoesNotRestoreOldId()
        {
            Mixpanel.Identify("old-user");
            Assert.AreEqual("old-user", _prefs.GetString(DistinctIdKey));

            _prefs.Fault = (operation, key) => operation == "SetString" && key == DistinctIdKey;
            Assert.DoesNotThrow(() => Mixpanel.Reset());

            string newId = Mixpanel.DistinctId;
            Assert.IsFalse(string.IsNullOrEmpty(newId));
            Assert.AreNotEqual("old-user", newId);
            Assert.AreEqual(newId, Mixpanel.DistinctId, "stable for the session");

            _prefs.Fault = (operation, key) => false;
            Mixpanel.Identify("next-user");
            Assert.AreEqual("next-user", _prefs.GetString(DistinctIdKey), "saved once storage works again");
            yield return null;
        }

        // 7 — Reset() (and so OptOutTracking()) resets the queue counters once the queue is
        // empty. On a full WebGL store those writes throw too, and if the start index can't be
        // reset the ID must not be either, or new events land below it and are never sent.
        [UnityTest]
        public IEnumerator Reset_WhenQueueCounterWritesFail_DoesNotThrowOrStrandNewEvents()
        {
            Mixpanel.Track("First");
            Mixpanel.Track("Second");
            MixpanelStorage.DeleteBatchTrackingData(MixpanelStorage.FlushType.EVENTS, 1);
            Assert.AreEqual(1, MixpanelStorage.EventStartIndex(), "start index moved past the sent event");

            _prefs.Fault = (operation, key) => operation == "SetInt" && key.EndsWith("StartIndex");
            Assert.DoesNotThrow(() => Mixpanel.Reset());
            Assert.DoesNotThrow(() => Mixpanel.Clear());
            Assert.DoesNotThrow(() => Mixpanel.OptOutTracking());

            _prefs.Fault = (operation, key) => false;
            Mixpanel.OptInTracking();
            Mixpanel.Track("AfterReset");
            var batch = MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.EVENTS, 50);
            StringAssert.Contains("AfterReset", batch.Payload, "new event is still picked up by the flush");
            yield return null;
        }

        // 8 — after Reset() on a full store, a restart must not load the previous user back.
        // ForgetCachedStorage() stands in for the restart: values are read from storage again.
        [UnityTest]
        public IEnumerator Reset_WhenWritesFail_OldUserDoesNotComeBackAfterRestart()
        {
            Mixpanel.Identify("user-a");
            Mixpanel.Register("plan", "pro");
            Mixpanel.RegisterOnce("first_seen", "today");

            _prefs.Fault = (operation, key) => operation == "SetString" || operation == "SetInt";
            Assert.DoesNotThrow(() => Mixpanel.Reset());
            ForgetCachedStorage();

            Assert.AreNotEqual("user-a", Mixpanel.DistinctId);
            Assert.IsFalse(MixpanelStorage.SuperProperties.ContainsKey("plan"));
            Assert.IsFalse(MixpanelStorage.OnceProperties.ContainsKey("first_seen"));
            yield return null;
        }

        // 9 — a failed opt-out write is saved on the next flush (the queues are empty after opt-out),
        // so it survives a restart.
        [UnityTest]
        public IEnumerator OptOut_WhenWriteFails_IsSavedAfterAFlushAndSurvivesRestart()
        {
            MixpanelStorage.IsTracking = true;
            _prefs.Fault = (operation, key) => operation == "SetInt" && key == IsTrackingKey;
            Assert.DoesNotThrow(() => Mixpanel.OptOutTracking());
            Assert.AreEqual(1, _prefs.GetInt(IsTrackingKey), "the write really failed");

            _prefs.Fault = (operation, key) => false;
            Mixpanel.Flush(); // every flush retries the failed save, even with nothing queued
            ForgetCachedStorage();

            Assert.AreEqual(0, _prefs.GetInt(IsTrackingKey));
            Assert.IsFalse(MixpanelStorage.IsTracking);
            yield return null;
        }

        // 10 — a failed Identify() write is saved on the next flush.
        [UnityTest]
        public IEnumerator Identify_WhenWriteFails_IsSavedAfterAFlushAndSurvivesRestart()
        {
            Mixpanel.Identify("user-a");
            _prefs.Fault = (operation, key) => operation == "SetString" && key == DistinctIdKey;
            Assert.DoesNotThrow(() => Mixpanel.Identify("user-b"));
            Assert.AreEqual("user-a", _prefs.GetString(DistinctIdKey), "the write really failed");

            _prefs.Fault = (operation, key) => false;
            Mixpanel.Flush(); // every flush retries the failed save, even with nothing queued
            ForgetCachedStorage();

            Assert.AreEqual("user-b", Mixpanel.DistinctId);
            yield return null;
        }

        // 11 — when a flush drains the queue it resets the counters; if the start index can't be
        // reset the ID must not be either, or new events land below it and are never sent.
        [UnityTest]
        public IEnumerator FlushDelete_WhenStartIndexResetFails_DoesNotStrandNewEvents()
        {
            Mixpanel.Track("First");
            Mixpanel.Track("Second");
            var first = MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.EVENTS, 1);
            MixpanelStorage.DeleteBatchTrackingData(MixpanelStorage.FlushType.EVENTS, first);
            Assert.AreEqual(1, MixpanelStorage.EventStartIndex());
            var second = MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.EVENTS, 1);

            _prefs.Fault = (operation, key) => operation == "SetInt" && key.EndsWith("StartIndex");
            Assert.DoesNotThrow(() => MixpanelStorage.DeleteBatchTrackingData(MixpanelStorage.FlushType.EVENTS, second));

            _prefs.Fault = (operation, key) => false;
            Mixpanel.Track("AfterDrain");
            var batch = MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.EVENTS, 50);
            StringAssert.Contains("AfterDrain", batch.Payload, "new event is still picked up by the flush");
            yield return null;
        }

        // 12 — while storage is full every Track() fails; only the first failure is a warning,
        // even when smaller writes (here Register) still succeed in between.
        [UnityTest]
        public IEnumerator Track_WhenWritesKeepFailing_LogsOneWarningPerSession()
        {
            int warnings = 0;
            Application.LogCallback count = (message, stack, type) =>
            {
                if (type == LogType.Warning && message.Contains("Couldn't write")) warnings++;
            };
            Application.logMessageReceived += count;
            try
            {
                _prefs.Fault = (operation, key) => operation == "SetString" && FaultyPreferences.IsTrackingKey(key);
                for (int i = 0; i < 5; i++)
                {
                    Mixpanel.Register("level", i);
                    Mixpanel.Track("Dropped");
                }
                Assert.AreEqual(1, warnings);
            }
            finally
            {
                Application.logMessageReceived -= count;
            }
            yield return null;
        }

        // 13 — a full queue refuses new items and keeps the ones already queued (as Android does).
        [UnityTest]
        public IEnumerator Track_WhenQueueIsFull_DropsNewEventsAndKeepsQueuedOnes()
        {
            Config.MaxQueueSize = 3;
            LogAssert.Expect(LogType.Warning, new Regex(@"\[Mixpanel\] The event queue is full \(3 items\)"));
            for (int i = 0; i < 5; i++) Mixpanel.Track("E" + i);

            var batch = MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.EVENTS, 50);
            Assert.AreEqual(3, batch.Count);
            StringAssert.Contains("\"E0\"", batch.Payload);
            StringAssert.Contains("\"E2\"", batch.Payload);
            StringAssert.DoesNotContain("\"E3\"", batch.Payload);

            // Once a flush delivers the queued items there is room again.
            MixpanelStorage.DeleteBatchTrackingData(MixpanelStorage.FlushType.EVENTS, batch);
            Mixpanel.Track("AfterFlush");
            StringAssert.Contains("AfterFlush",
                MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.EVENTS, 50).Payload);
            yield return null;
        }

        // 14 — the event and people queues are capped separately; 0 means no limit.
        [UnityTest]
        public IEnumerator QueueCap_AppliesPerQueueAndZeroMeansNoLimit()
        {
            Config.MaxQueueSize = 2;
            for (int i = 0; i < 3; i++) Mixpanel.Track("E" + i);
            Mixpanel.People.Set("plan", "pro");
            Assert.AreEqual(2, MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.EVENTS, 50).Count);
            Assert.AreEqual(1, MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.PEOPLE, 50).Count);

            Config.MaxQueueSize = 0;
            for (int i = 0; i < 5; i++) Mixpanel.Track("More" + i);
            Assert.AreEqual(7, MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.EVENTS, 50).Count);
            yield return null;
        }

        // 15 — MaxQueueSize -1 (the default in the settings asset) uses the platform default.
        [UnityTest]
        public IEnumerator Settings_MaxQueueSize_MinusOneUsesPlatformDefault()
        {
            MixpanelSettings settings = ScriptableObject.CreateInstance<MixpanelSettings>();
            // ApplyToConfig() sets every Config value; put the others back afterwards.
            string trackUrl = Config.TrackUrl, engageUrl = Config.EngageUrl;
            bool showDebug = Config.ShowDebug, manualInit = Config.ManualInitialization;
            float flushInterval = Config.FlushInterval;
            try
            {
                Assert.AreEqual(-1, settings.MaxQueueSize);
                settings.ApplyToConfig();
                Assert.AreEqual(Config.DefaultMaxQueueSize, Config.MaxQueueSize);
                settings.MaxQueueSize = 0;
                settings.ApplyToConfig();
                Assert.AreEqual(0, Config.MaxQueueSize);
                settings.MaxQueueSize = 250;
                settings.ApplyToConfig();
                Assert.AreEqual(250, Config.MaxQueueSize);

                Assert.AreEqual(-1, settings.MaxQueueSizeKB);
                Assert.AreEqual(Config.DefaultMaxQueueBytes, Config.MaxQueueBytes);
                settings.MaxQueueSizeKB = 100;
                settings.ApplyToConfig();
                Assert.AreEqual(100 * 1024, Config.MaxQueueBytes);
                settings.MaxQueueSizeKB = 0;
                settings.ApplyToConfig();
                Assert.AreEqual(0, Config.MaxQueueBytes);
            }
            finally
            {
                Object.DestroyImmediate(settings);
                Config.TrackUrl = trackUrl;
                Config.EngageUrl = engageUrl;
                Config.ShowDebug = showDebug;
                Config.ManualInitialization = manualInit;
                Config.FlushInterval = flushInterval;
            }
            yield return null;
        }

        // 16 — the size budget covers both queues together: large events fill it before the item
        // cap, new events and people updates are then dropped, and a flush frees the space again.
        [UnityTest]
        public IEnumerator QueueBytes_WhenBudgetIsReached_DropsNewItemsUntilAFlushFreesSpace()
        {
            Config.MaxQueueBytes = 8 * 1024;
            string big = new string('x', 1500);
            LogAssert.Expect(LogType.Warning, new Regex(@"\[Mixpanel\] The event queue is full \(8 KB\)"));
            for (int i = 0; i < 20; i++) Mixpanel.Track("Big" + i, "blob", big);

            var events = MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.EVENTS, 50);
            Assert.Greater(events.Count, 0);
            Assert.Less(events.Count, 20, "the budget stopped the queue before all 20 were stored");
            int stored = MixpanelStorage.QueuedBytes(MixpanelStorage.FlushType.EVENTS);
            Assert.LessOrEqual(stored, 8 * 1024);
            Assert.Greater(stored + stored / events.Count, 8 * 1024, "one more event would not have fit");

            Mixpanel.People.Set("blob", new string('y', 3000)); // bigger than the space left
            Assert.AreEqual(0, MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.PEOPLE, 50).Count,
                "the budget is shared, so the people update is dropped too");

            MixpanelStorage.DeleteBatchTrackingData(MixpanelStorage.FlushType.EVENTS, events);
            Assert.AreEqual(0, MixpanelStorage.QueuedBytes(MixpanelStorage.FlushType.EVENTS), "counter back to 0 once drained");
            Mixpanel.Track("AfterFlush", "blob", big);
            StringAssert.Contains("AfterFlush",
                MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.EVENTS, 50).Payload);
            yield return null;
        }

        // The WebGL quota counts UTF-8 bytes, so non-ASCII text (here CJK, 3 bytes per char) must
        // count as bytes, not chars, or the budget lets the queue grow ~3x past it.
        [UnityTest]
        public IEnumerator QueueBytes_CountsUtf8BytesForNonAsciiText()
        {
            Config.MaxQueueBytes = 64 * 1024;
            Mixpanel.Track("Item Viewed", "item_name", new string('漢', 1000));

            string payload = _prefs.StoredPayloads.Single(p => p.Contains("Item Viewed"));
            int expected = "Event0".Length + System.Text.Encoding.UTF8.GetByteCount(payload);
            Assert.AreEqual(expected, MixpanelStorage.QueuedBytes(MixpanelStorage.FlushType.EVENTS));
            Assert.Greater(expected, payload.Length + 1900, "counted as bytes, not chars");

            var batch = MixpanelStorage.DequeueBatchTrackingDataRaw(MixpanelStorage.FlushType.EVENTS, 50);
            Mixpanel.Track("Second");
            MixpanelStorage.DeleteBatchTrackingData(MixpanelStorage.FlushType.EVENTS, batch);
            string second = _prefs.StoredPayloads.Single(p => p.Contains("Second"));
            Assert.AreEqual("Event1".Length + System.Text.Encoding.UTF8.GetByteCount(second),
                MixpanelStorage.QueuedBytes(MixpanelStorage.FlushType.EVENTS), "the deleted item's bytes come off the counter");
            yield return null;
        }

        // 17 — Reset() empties the queues, so the size counter goes back to 0 too.
        [UnityTest]
        public IEnumerator QueueBytes_ResetClearsTheCounter()
        {
            Config.MaxQueueBytes = 64 * 1024;
            Mixpanel.Track("A");
            Mixpanel.People.Set("plan", "pro");
            Assert.Greater(MixpanelStorage.QueuedBytes(MixpanelStorage.FlushType.EVENTS), 0);
            Assert.Greater(MixpanelStorage.QueuedBytes(MixpanelStorage.FlushType.PEOPLE), 0);

            Mixpanel.Reset();

            Assert.AreEqual(0, MixpanelStorage.QueuedBytes(MixpanelStorage.FlushType.EVENTS));
            Assert.AreEqual(0, MixpanelStorage.QueuedBytes(MixpanelStorage.FlushType.PEOPLE));
            yield return null;
        }

        [UnityTest]
        public IEnumerator QueueBytes_CounterIsClearedWhenTheQueueDrainsWithoutALimit()
        {
            Config.MaxQueueBytes = 64 * 1024;
            Mixpanel.Track("A");
            Assert.Greater(MixpanelStorage.QueuedBytes(MixpanelStorage.FlushType.EVENTS), 0);

            // A later release turns the limit off, then the queue drains. If the limit comes back,
            // an old counter must not make the empty queue look full.
            Config.MaxQueueBytes = 0;
            Mixpanel.Reset();

            Assert.AreEqual(0, MixpanelStorage.QueuedBytes(MixpanelStorage.FlushType.EVENTS));
            yield return null;
        }

        [UnityTest]
        public IEnumerator QueueBytes_UnreadableItemIsStillDeleted()
        {
            Config.MaxQueueBytes = 64 * 1024;
            Mixpanel.Track("A");
            Assert.IsNotEmpty(_prefs.StoredPayloads);

            // A custom IPreferences that can't read a damaged item must not block its removal.
            _prefs.Fault = (operation, key) => operation == "GetString" && FaultyPreferences.IsTrackingKey(key);
            Assert.DoesNotThrow(() => Mixpanel.Reset());
            _prefs.Fault = (operation, key) => false;

            Assert.IsEmpty(_prefs.StoredPayloads);
            yield return null;
        }

        /// <summary>
        /// MixpanelStorage caches identity and properties in static fields. Clear them so each
        /// test reads its own IPreferences, and nothing written here reaches real PlayerPrefs.
        /// </summary>
        private static void ForgetCachedStorage()
        {
            foreach (string name in new[] { "_distinctId", "_superProperties", "_onceProperties", "_timedEvents" })
                StorageField(name).SetValue(null, null);
            foreach (string name in new[] { "_distinctIdUnsaved", "_isTrackingUnsaved", "_writeFailureLogged", "_queueFullLogged" })
                StorageField(name).SetValue(null, false);
        }

        private static FieldInfo StorageField(string name)
        {
            FieldInfo field = typeof(MixpanelStorage).GetField(name, BindingFlags.NonPublic | BindingFlags.Static);
            if (field == null) throw new System.MissingFieldException(nameof(MixpanelStorage), name);
            return field;
        }
    }
}
