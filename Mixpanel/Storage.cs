using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace mixpanel
{
    public static class MixpanelStorage
    {
        internal sealed class StoredBatch
        {
            internal readonly List<string> TrackingKeys;
            internal readonly string Payload;

            internal int Count => TrackingKeys.Count;

            internal StoredBatch(List<string> trackingKeys, string payload)
            {
                TrackingKeys = trackingKeys;
                Payload = payload;
            }
        }

        private static bool IsLegacySerializedValue(string json)
        {
            if (string.IsNullOrEmpty(json)) return false;

            const string legacyPrefix = "{\"_valueType\":";
            int startIndex = 0;
            while (startIndex < json.Length && char.IsWhiteSpace(json[startIndex]))
            {
                startIndex++;
            }

            if (startIndex > json.Length - legacyPrefix.Length) return false;
            bool hasLegacyPrefix = string.Compare(
                json,
                startIndex,
                legacyPrefix,
                0,
                legacyPrefix.Length,
                StringComparison.Ordinal) == 0;
            if (!hasLegacyPrefix) return false;

            int valueTypeIndex = startIndex + legacyPrefix.Length;
            if (valueTypeIndex >= json.Length) return false;

            // JsonUtility emits ValueTypes as an integer, but a user payload may
            // also legitimately start with a top-level "_valueType" numeric
            // property. Require additional JsonUtility backing fields before
            // treating stored data as legacy format.
            char valueType = json[valueTypeIndex];
            return valueType >= '0' && valueType <= '9'
                && HasJsonUtilityField(json, startIndex, "\"_dataType\":")
                && (HasJsonUtilityField(json, startIndex, "\"_arrayData\":")
                    || (HasJsonUtilityField(json, startIndex, "\"_containerKeys\":")
                        && HasJsonUtilityField(json, startIndex, "\"_containerValues\":")));
        }

        private static bool HasJsonUtilityField(string json, int startIndex, string field)
        {
            return json.IndexOf(field, startIndex, StringComparison.Ordinal) >= 0;
        }

        private static void EnsureStoredPayloadIsObjectJson(string json)
        {
            int startIndex = 0;
            while (startIndex < json.Length && char.IsWhiteSpace(json[startIndex]))
            {
                startIndex++;
            }

            int endIndex = json.Length - 1;
            while (endIndex >= startIndex && char.IsWhiteSpace(json[endIndex]))
            {
                endIndex--;
            }

            if (startIndex > endIndex || json[startIndex] != '{' || json[endIndex] != '}')
                throw new FormatException("Stored tracking payload is not a JSON object.");
        }

        // Deserializes stored Value data, accepting both JsonUtility-backed data and
        // the newer Value.ToString() format during migration.
        private static Value DeserializeStored(string json)
        {
            if (string.IsNullOrEmpty(json)) return new Value();
            if (IsLegacySerializedValue(json))
                return JsonUtility.FromJson<Value>(json);
            return Value.Deserialize(json);
        }

        private static string SerializeStored(Value value)
        {
            return value == null ? "null" : value.ToString();
        }

        private static string NormalizeStoredPayload(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new FormatException("Stored tracking payload is empty.");

            string normalizedPayload = IsLegacySerializedValue(json)
                ? JsonUtility.FromJson<Value>(json).ToString()
                : json;
            EnsureStoredPayloadIsObjectJson(normalizedPayload);
            return normalizedPayload;
        }
        #region Preferences
        private static IPreferences PreferencesSource = new PlayerPreferences();

        public static void SetPreferencesSource(IPreferences preferences)
        {
            PreferencesSource = preferences;
        }

        // Writes can throw (WebGL PlayerPrefs quota, or a custom IPreferences), so they return
        // false instead of throwing into game code (SDK-347).
        private static bool TrySetString(string key, string value)
        {
            try
            {
                PreferencesSource.SetString(key, value);
                return true;
            }
            catch (Exception e)
            {
                LogWriteFailure(key, e);
                return false;
            }
        }

        private static bool TrySetInt(string key, int value)
        {
            try
            {
                PreferencesSource.SetInt(key, value);
                return true;
            }
            catch (Exception e)
            {
                LogWriteFailure(key, e);
                return false;
            }
        }

        private static bool TryDeleteKey(string key)
        {
            try
            {
                PreferencesSource.DeleteKey(key);
                return true;
            }
            catch (Exception e)
            {
                LogWriteFailure(key, e);
                return false;
            }
        }

        private static bool _writeFailureLogged;

        // One warning per session (a full store fails every Track); the rest go to the ShowDebug log.
        private static void LogWriteFailure(string key, Exception e)
        {
            string message = "Couldn't write " + key + ": " + e.Message;
            if (_writeFailureLogged)
            {
                Mixpanel.Log(message);
                return;
            }
            _writeFailureLogged = true;
            Debug.LogWarning("[Mixpanel] " + message);
        }

        #endregion

        #region HasMigratedFrom1To2

        private const string HasMigratedFrom1To2Name = "Mixpanel.HasMigratedFrom1To2";

        internal static bool HasMigratedFrom1To2
        {
            get => Convert.ToBoolean(PreferencesSource.GetInt(HasMigratedFrom1To2Name, 0));
            // If this fails the migration just runs again on the next init.
            set => TrySetInt(HasMigratedFrom1To2Name, Convert.ToInt32(value));
        }

        #endregion

        #region DistinctId

        private const string DistinctIdName = "Mixpanel.DistinctId";

        private static string _distinctId;

        // Last write failed: memory is the source of truth until SaveUnsavedValues() succeeds.
        private static bool _distinctIdUnsaved;

        // "" (from Reset) deletes the key: that works on a full store and loads the same as "".
        private static bool SaveDistinctId()
        {
            return string.IsNullOrEmpty(_distinctId)
                ? TryDeleteKey(DistinctIdName)
                : TrySetString(DistinctIdName, _distinctId);
        }

        public static string DistinctId
        {
            get
            {
                if (!string.IsNullOrEmpty(_distinctId)) return _distinctId;
                if (!_distinctIdUnsaved && PreferencesSource.HasKey(DistinctIdName))
                {
                    _distinctId = PreferencesSource.GetString(DistinctIdName);
                }
                // Generate a Unique ID for this client if still null or empty
                // https://devblogs.microsoft.com/oldnewthing/?p=21823
                if (string.IsNullOrEmpty(_distinctId)) DistinctId = Guid.NewGuid().ToString();
                return _distinctId;
            }
            set
            {
                _distinctId = value;
                _distinctIdUnsaved = !SaveDistinctId();
            }
        }

        #endregion

        #region Track

        private const string EventAutoIncrementingIdName = "EventAutoIncrementingID";
        private const string PeopleAutoIncrementingIdName = "PeopleAutoIncrementingID";

        // For performance, we can store the lowest unsent event ID to prevent searching from 0.
        // This search process can be slow if the auto-increment ID gets large enough.
        private const string EventStartIndexName = "EventStartIndex";
        private const string PeopleStartIndexName = "PeopleStartIndex";

        internal enum FlushType
        {
            EVENTS,
            PEOPLE,
        }

        private static string TrackingKey(FlushType flushType, int dataIndex)
        {
            return (flushType == FlushType.EVENTS) ? "Event" + dataIndex.ToString() : "People" + dataIndex.ToString();
        }

        private static string TrackingIdKey(FlushType flushType)
        {
            return (flushType == FlushType.EVENTS) ? EventAutoIncrementingIdName : PeopleAutoIncrementingIdName;
        }

        private static string StartIndexKey(FlushType flushType)
        {
            return (flushType == FlushType.EVENTS) ? EventStartIndexName : PeopleStartIndexName;
        }

        private static int NextTrackingId(FlushType flushType)
        {
            return (flushType == FlushType.EVENTS) ? EventAutoIncrementingID() : PeopleAutoIncrementingID();
        }

        private static int CurrentStartIndex(FlushType flushType)
        {
            return (flushType == FlushType.EVENTS) ? EventStartIndex() : PeopleStartIndex();
        }

        private static int AdvanceStartIndex(FlushType flushType, int startIndex, int maxIndex)
        {
            while (startIndex <= maxIndex && !PreferencesSource.HasKey(TrackingKey(flushType, startIndex)))
            {
                startIndex++;
            }

            return startIndex;
        }

        private static int NormalizeStartIndex(FlushType flushType)
        {
            int oldStartIndex = CurrentStartIndex(flushType);
            int newStartIndex = AdvanceStartIndex(flushType, oldStartIndex, NextTrackingId(flushType) - 1);
            if (newStartIndex != oldStartIndex)
            {
                PreferencesSource.SetInt(StartIndexKey(flushType), newStartIndex);
            }

            return newStartIndex;
        }

        // True once a full queue has been logged as a warning; reset when an item is queued again.
        private static bool _queueFullLogged;

        // Queued items, counted as the slots between the start index and the next ID. Slots left
        // empty (a corrupt payload that was removed) are counted too, so this is an upper bound.
        private static int QueuedCount(FlushType flushType)
        {
            return NextTrackingId(flushType) - CurrentStartIndex(flushType);
        }

        // Size of both queues together, kept in a counter per queue so Track() doesn't have to read
        // every queued item. Only kept while MaxQueueBytes is set. The counter is reset to 0
        // whenever its queue drains, which also corrects any drift (items queued before an upgrade,
        // or a counter write that failed on a full store).
        private const string EventQueuedBytesName = "EventQueuedBytes";
        private const string PeopleQueuedBytesName = "PeopleQueuedBytes";

        private static string QueuedBytesKey(FlushType flushType)
        {
            return (flushType == FlushType.EVENTS) ? EventQueuedBytesName : PeopleQueuedBytesName;
        }

        internal static int QueuedBytes(FlushType flushType)
        {
            return PreferencesSource.GetInt(QueuedBytesKey(flushType), 0);
        }

        private static void AddQueuedBytes(FlushType flushType, int delta)
        {
            if (Config.MaxQueueBytes <= 0) return;
            TrySetInt(QueuedBytesKey(flushType), Math.Max(0, QueuedBytes(flushType) + delta));
        }

        // Cleared even while there is no limit, so a counter left from a release that had one
        // can't make an empty queue look full if the limit is turned on again.
        private static void ResetQueuedBytes(FlushType flushType)
        {
            TryDeleteKey(QueuedBytesKey(flushType));
        }

        // The WebGL quota counts strings as UTF-8, so count bytes, not chars: non-ASCII text (CJK,
        // emoji) takes 2-4 bytes per char. Keys are ASCII.
        private static int QueuedItemSize(string trackingKey, string payload)
        {
            return trackingKey.Length + Encoding.UTF8.GetByteCount(payload);
        }

        // Deletes a queued item and takes its size off the counter.
        private static void DeleteQueuedItem(FlushType flushType, string trackingKey)
        {
            int size = 0;
            if (Config.MaxQueueBytes > 0)
            {
                // A damaged item may not be readable; delete it anyway. The counter is corrected
                // when the queue drains.
                try { size = QueuedItemSize(trackingKey, PreferencesSource.GetString(trackingKey)); }
                catch (Exception) { }
            }
            PreferencesSource.DeleteKey(trackingKey);
            if (size > 0) AddQueuedBytes(flushType, -size);
        }

        private static void LogQueueFull(FlushType flushType, string limit, string setting)
        {
            string message = "The " + (flushType == FlushType.EVENTS ? "event" : "people") + " queue is full ("
                + limit + "), so this item was dropped. Change " + setting + " in the Mixpanel settings to raise the limit.";
            if (_queueFullLogged) Mixpanel.Log(message);
            else
            {
                _queueFullLogged = true;
                Debug.LogWarning("[Mixpanel] " + message);
            }
        }

        internal static void EnqueueTrackingData(Value data, FlushType flushType)
        {
            // As Android does when its database is over the limit, a full queue refuses the new item
            // and keeps what is already queued. This leaves room in PlayerPrefs for the game's own data.
            if (Config.MaxQueueSize > 0 && QueuedCount(flushType) >= Config.MaxQueueSize)
            {
                LogQueueFull(flushType, Config.MaxQueueSize + " items", "MaxQueueSize");
                return;
            }

            int trackingDataId = NextTrackingId(flushType);
            String trackingKey = TrackingKey(flushType, trackingDataId);
            data["id"] = trackingKey;
            string payload = SerializeStored(data);
            int size = QueuedItemSize(trackingKey, payload);
            if (Config.MaxQueueBytes > 0
                && QueuedBytes(FlushType.EVENTS) + QueuedBytes(FlushType.PEOPLE) + size > Config.MaxQueueBytes)
            {
                LogQueueFull(flushType, Config.MaxQueueBytes / 1024 + " KB", "MaxQueueSizeKB");
                return;
            }

            if (TrySetString(trackingKey, payload) && IncreaseTrackingDataID(flushType))
            {
                AddQueuedBytes(flushType, size);
                _queueFullLogged = false;
                return;
            }

            // A write failed: drop the item and clear its slot so the next enqueue starts clean.
            TryDeleteKey(trackingKey);
        }

        internal static int EventAutoIncrementingID()
        {
            return PreferencesSource.GetInt(EventAutoIncrementingIdName, 0);
        }

        internal static int PeopleAutoIncrementingID()
        {
            return PreferencesSource.GetInt(PeopleAutoIncrementingIdName, 0);
        }

        internal static int EventStartIndex()
        {
            return PreferencesSource.GetInt(EventStartIndexName, 0);
        }

        internal static int PeopleStartIndex()
        {
            return PreferencesSource.GetInt(PeopleStartIndexName, 0);
        }

        private static bool IncreaseTrackingDataID(FlushType flushType)
        {
            int id = NextTrackingId(flushType);
            id += 1;
            return TrySetInt(TrackingIdKey(flushType), id);
        }

        internal static StoredBatch DequeueBatchTrackingDataRaw(FlushType flushType, int batchSize)
        {
            List<string> trackingKeys = new List<string>(Math.Max(batchSize, 0));
            StringBuilder payload = new StringBuilder(256);
            payload.Append('[');

            string startIndexKey = StartIndexKey(flushType);
            int oldStartIndex = NormalizeStartIndex(flushType);
            int newStartIndex = oldStartIndex;
            int dataIndex = oldStartIndex;
            int maxIndex = NextTrackingId(flushType) - 1;
            bool wroteItem = false;
            while (trackingKeys.Count < batchSize && dataIndex <= maxIndex) {
                String trackingKey = TrackingKey(flushType, dataIndex);
                if (PreferencesSource.HasKey(trackingKey)) {
                    try {
                        string normalizedPayload = NormalizeStoredPayload(PreferencesSource.GetString(trackingKey));
                        if (wroteItem) payload.Append(", ");
                        payload.Append(normalizedPayload);
                        wroteItem = true;
                        trackingKeys.Add(trackingKey);
                    }
                    catch (Exception e) {
                        Mixpanel.LogError($"There was an error processing stored tracking payload '{trackingKey}': " + e);
                        DeleteQueuedItem(flushType, trackingKey);

                        if (trackingKeys.Count == 0) {
                            // Only update if we didn't find a key prior to deleting this key, since the prior key would be a lower valid index.
                            newStartIndex = Math.Min(dataIndex + 1, maxIndex + 1);
                        }
                    }
                }
                else if (trackingKeys.Count == 0) {
                    // Keep updating the start index as long as we haven't found anything for our batch yet -- we're looking for the minimum index.
                    newStartIndex = Math.Min(dataIndex + 1, maxIndex + 1);
                }
                dataIndex++;
            }

            if (newStartIndex != oldStartIndex) {
                PreferencesSource.SetInt(startIndexKey, newStartIndex);
            }

            payload.Append(']');
            return new StoredBatch(trackingKeys, payload.ToString());
        }

        internal static void DeleteBatchTrackingData(FlushType flushType, int batchSize)
        {
            int deletedCount = 0;
            string startIndexKey = StartIndexKey(flushType);
            int oldStartIndex = CurrentStartIndex(flushType);
            int newStartIndex = oldStartIndex;
            int dataIndex = oldStartIndex;
            int maxIndex = NextTrackingId(flushType) - 1;
            while (deletedCount < batchSize && dataIndex <= maxIndex) {
                String trackingKey = TrackingKey(flushType, dataIndex);
                if (PreferencesSource.HasKey(trackingKey)) {
                    DeleteQueuedItem(flushType, trackingKey);
                    deletedCount++;
                }
                newStartIndex = Math.Min(dataIndex + 1, maxIndex + 1);
                dataIndex++;
            }

            bool deletedAllTrackingData = dataIndex > maxIndex; // if true, we iterated through all events.
            if (deletedAllTrackingData) {
                // For performance reasons, reset the tracking data ID to 0 if all data stored in PlayerPrefs has been deleted.
                // Otherwise, there can be a large number of string concatenation and PreferencesSource.Haskey calls (in extreme cases, 100K+).
                // See https://github.com/mixpanel/mixpanel-unity/pull/152 for context
                // Start index first: if it can't be reset, keep the ID too, or new events would be skipped.
                if (TrySetInt(startIndexKey, 0)) TrySetInt(TrackingIdKey(flushType), 0);
                ResetQueuedBytes(flushType);
            }
            else if (newStartIndex != oldStartIndex) {
                // There are unsent batches, store the index of where to resume searching for next time.
                TrySetInt(startIndexKey, newStartIndex);
            }
        }

        internal static void DeleteBatchTrackingData(FlushType flushType, StoredBatch batch)
        {
            if (batch == null || batch.Count == 0) return;

            foreach (string trackingKey in batch.TrackingKeys) {
                if (PreferencesSource.HasKey(trackingKey)) {
                    DeleteQueuedItem(flushType, trackingKey);
                }
            }

            string startIndexKey = StartIndexKey(flushType);
            int oldStartIndex = CurrentStartIndex(flushType);
            int maxIndex = NextTrackingId(flushType) - 1;
            int newStartIndex = AdvanceStartIndex(flushType, oldStartIndex, maxIndex);

            if (newStartIndex > maxIndex) {
                // Reset the ids when the queue drains so future flushes do not
                // keep scanning sparse, ever-growing PlayerPrefs keys.
                // Start index first: if it can't be reset, keep the ID too, or new events would be skipped.
                if (TrySetInt(startIndexKey, 0)) TrySetInt(TrackingIdKey(flushType), 0);
                ResetQueuedBytes(flushType);
            }
            else if (newStartIndex != oldStartIndex) {
                TrySetInt(startIndexKey, newStartIndex);
            }

            SaveUnsavedValues();
        }

        // Retries identity and opt-out writes that failed, so they survive a restart.
        internal static void SaveUnsavedValues()
        {
            if (_distinctIdUnsaved) _distinctIdUnsaved = !SaveDistinctId();
            if (_isTrackingUnsaved) _isTrackingUnsaved = !TrySetInt(IsTrackingName, _isTracking ? 1 : 0);
        }

        internal static void DeleteAllTrackingData(FlushType flushType)
        {
            DeleteBatchTrackingData(flushType, int.MaxValue);
        }

        #endregion

        #region IsTracking

        private const string IsTrackingName = "Mixpanel.IsTracking";

        private static bool _isTracking;

        // Last write failed: the getter must not re-read the stale stored value.
        private static bool _isTrackingUnsaved;

        public static bool IsTracking
        {
            get
            {
                if (_isTrackingUnsaved) return _isTracking;
                if (!PreferencesSource.HasKey(IsTrackingName)) IsTracking = true;
                else _isTracking = PreferencesSource.GetInt(IsTrackingName) == 1;
                return _isTracking;
            }
            set
            {
                _isTracking = value;
                _isTrackingUnsaved = !TrySetInt(IsTrackingName, _isTracking ? 1 : 0);
            }
        }

        #endregion

        #region OnceProperties

        private const string OncePropertiesName = "Mixpanel.OnceProperties";

        private static Value _onceProperties;

        internal static Value OnceProperties
        {
            get
            {
                if (_onceProperties != null) return _onceProperties;
                if (!PreferencesSource.HasKey(OncePropertiesName)) OnceProperties = new Value();
                else
                {
                    _onceProperties = DeserializeStored(PreferencesSource.GetString(OncePropertiesName));
                }
                return _onceProperties;
            }
            set
            {
                _onceProperties = value;
                TrySetString(OncePropertiesName, SerializeStored(_onceProperties));
            }
        }

        internal static void ResetOnceProperties()
        {
            Value properties = OnceProperties;
            properties.OnRecycle();
            // Delete, not write: works on a full store and loads the same as empty.
            _onceProperties = properties;
            TryDeleteKey(OncePropertiesName);
        }

        #endregion

        #region SuperProperties

        private const string SuperPropertiesName = "Mixpanel.SuperProperties";

        private static Value _superProperties;

        internal static Value SuperProperties
        {
            get
            {
                if (_superProperties != null) return _superProperties;
                if (!PreferencesSource.HasKey(SuperPropertiesName)) SuperProperties = new Value();
                else
                {
                    _superProperties = DeserializeStored(PreferencesSource.GetString(SuperPropertiesName));
                }
                return _superProperties;
            }
            set
            {
                _superProperties = value;
                TrySetString(SuperPropertiesName, SerializeStored(_superProperties));
            }
        }

        internal static void ResetSuperProperties()
        {
            Value properties = SuperProperties;
            properties.OnRecycle();
            // Delete, not write: works on a full store and loads the same as empty.
            _superProperties = properties;
            TryDeleteKey(SuperPropertiesName);
        }

        #endregion

        #region TimedEvents

        private const string TimedEventsName = "Mixpanel.TimedEvents";

        private static Value _timedEvents;

        internal static Value TimedEvents
        {
            get
            {
                if (_timedEvents != null) return _timedEvents;
                if (!PreferencesSource.HasKey(TimedEventsName)) TimedEvents = new Value();
                else
                {
                    _timedEvents = DeserializeStored(PreferencesSource.GetString(TimedEventsName));
                }
                return _timedEvents;
            }
            set
            {
                _timedEvents = value;
                TrySetString(TimedEventsName, SerializeStored(_timedEvents));
            }
        }

        internal static void ResetTimedEvents()
        {
            Value properties = TimedEvents;
            properties.OnRecycle();
            // Delete, not write: works on a full store and loads the same as empty.
            _timedEvents = properties;
            TryDeleteKey(TimedEventsName);
        }

        #endregion
    }
}
