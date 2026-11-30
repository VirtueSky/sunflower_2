using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace VirtueSky.DataStorage
{
    public enum GameDataLoadStatus
    {
        /// <summary>Main data file was read successfully.</summary>
        Loaded,

        /// <summary>No data on disk yet (first launch or data deleted).</summary>
        NoData,

        /// <summary>Main data file was missing/empty/corrupt and data was restored from the backup file.</summary>
        RecoveredFromBackup,

        /// <summary>Main data file was corrupt and no usable backup existed; started with empty data.
        /// The corrupt file is kept as <c>data_{profile}.dat.corrupt</c> for diagnosis.</summary>
        ResetCorrupt,
    }

    public static class GameData
    {
        private static bool isInitialized;
        private static int profile;
        private static Dictionary<string, byte[]> datas = new();
        private const int INIT_SIZE = 64;
        public static bool IsAutoSave { get; set; } = true;
        public static event Action OnSaveEvent;

        /// <summary>
        /// Raised when writing the data file fails (e.g. disk full). The previous data file is left intact
        /// and in-memory data stays dirty, so the next save will retry.
        /// May be raised while the app is going to background (OnApplicationPause).
        /// </summary>
        public static event Action<Exception> OnSaveFailed;

        /// <summary>
        /// Raised when <see cref="Load"/> had to recover (status <see cref="GameDataLoadStatus.RecoveredFromBackup"/>
        /// or <see cref="GameDataLoadStatus.ResetCorrupt"/>). The first load happens before any scene is loaded,
        /// so also check <see cref="LastLoadStatus"/>.
        /// </summary>
        public static event Action<GameDataLoadStatus> OnLoadRecovered;

        public static GameDataLoadStatus LastLoadStatus { get; private set; } = GameDataLoadStatus.NoData;

        // Dirty tracking: dataVersion increments on every mutation, savedVersion is the version persisted on disk.
        private static long dataVersion;
        private static long savedVersion;

        // Ordering of overlapping saves (SaveAsync + Save): an older snapshot must never overwrite a newer one.
        private static long saveSequence;
        private static long committedSequence;

        // Incremented on every Load so an in-flight async save of a previous profile does not touch current state.
        private static int loadEpoch;
        private static int pendingAsyncSaves;

        private const string TMP_EXT = ".tmp";
        private const string BAK_EXT = ".bak";
        private const string CORRUPT_EXT = ".corrupt";

        #region Internal Stuff

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Init()
        {
            if (isInitialized) return;
            isInitialized = true;
            Load();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte[] Serialize<T>(T data)
        {
            return SerializeAdapter.ToBinary(data);
        }


        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T Deserialize<T>(byte[] bytes)
        {
            return SerializeAdapter.FromBinary<T>(bytes);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void RequireNullCheck()
        {
            if (datas == null) Load();
            if (datas == null) throw new NullReferenceException();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MarkDirty() => dataVersion++;

        private static bool IsDirty => dataVersion != savedVersion;

        private static string FileName => $"data_{profile}.dat";

        private static string GetPath => GetDataPath(FileName);

        static string GetDataPath(string name)
        {
            var persistentDataPath = GetPersistentDataPath();
            if (!Directory.Exists(persistentDataPath))
            {
                Directory.CreateDirectory(persistentDataPath);
            }

            return Path.Combine(persistentDataPath, name);
        }

        public static string GetPersistentDataPath()
        {
#if UNITY_EDITOR
            return Path.Combine(Directory.GetParent(Application.dataPath).FullName, "TempDataStorage");
#else
            return Application.persistentDataPath;
#endif
        }

        /// <summary>
        /// Move a fully written temp file over the data file. Keeps the previous data file as backup.
        /// If this throws, the data file is untouched (or, on the fallback path, the backup holds the previous data).
        /// </summary>
        private static void CommitTempFile(string tmpPath, string path)
        {
            string bakPath = path + BAK_EXT;
            if (!File.Exists(path))
            {
                File.Move(tmpPath, path);
                return;
            }

            try
            {
                File.Replace(tmpPath, path, bakPath, true);
            }
            catch (Exception e) when ((e is PlatformNotSupportedException || e is NotImplementedException ||
                                       e is IOException) && File.Exists(tmpPath))
            {
                // Non-atomic fallback (File.Replace unsupported/failing on this runtime):
                // backup first so the previous data is always recoverable. If this throws (e.g. disk full),
                // either the data file is untouched or the backup holds the previous data.
                if (File.Exists(path))
                {
                    File.Copy(path, bakPath, true);
                    File.Delete(path);
                }

                File.Move(tmpPath, path);
            }
        }

        private static void WriteTempFile(string tmpPath, byte[] bytes)
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
        }

        private static bool IsSaveIOException(Exception e) =>
            e is IOException || e is UnauthorizedAccessException;

        private static void HandleSaveFailed(Exception e, string tmpPath)
        {
            TryDeleteFile(tmpPath);
            Debug.LogWarning($"[GameData] Save failed ({e.GetType().Name}): {e.Message}");
            try
            {
                OnSaveFailed?.Invoke(e);
            }
            catch (Exception handlerException)
            {
                Debug.LogException(handlerException);
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
                // best effort
            }
        }

        private static void CleanupTempFiles(string path)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                string name = Path.GetFileName(path);
                if (dir == null || !Directory.Exists(dir)) return;
                foreach (var file in Directory.GetFiles(dir, name + "*" + TMP_EXT))
                {
                    TryDeleteFile(file);
                }
            }
            catch (Exception)
            {
                // best effort
            }
        }

        private enum ReadResult
        {
            Ok,
            Missing,
            Empty,
            Corrupt
        }

        private static ReadResult TryReadFile(string path, out Dictionary<string, byte[]> result)
        {
            result = null;
            byte[] bytes;
            try
            {
                if (!File.Exists(path)) return ReadResult.Missing;
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[GameData] Can not read {Path.GetFileName(path)}: {e.Message}");
                return ReadResult.Corrupt;
            }

            if (bytes.Length == 0) return ReadResult.Empty;

            try
            {
                result = Deserialize<Dictionary<string, byte[]>>(bytes);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[GameData] Can not deserialize {Path.GetFileName(path)}: {e.Message}");
                return ReadResult.Corrupt;
            }

            return result == null ? ReadResult.Corrupt : ReadResult.Ok;
        }

        private static void KeepCorruptFile(string path)
        {
            try
            {
                string corruptPath = path + CORRUPT_EXT;
                if (File.Exists(corruptPath)) File.Delete(corruptPath);
                File.Move(path, corruptPath);
            }
            catch (Exception)
            {
                // best effort; the next successful save overwrites the corrupt file anyway
            }
        }

        private static void ApplyLoaded(string path, ReadResult mainResult, Dictionary<string, byte[]> loaded)
        {
            loadEpoch++;
            GameDataLoadStatus status;

            if (mainResult == ReadResult.Ok)
            {
                datas = loaded;
                status = GameDataLoadStatus.Loaded;
            }
            else if (TryReadFile(path + BAK_EXT, out var backup) == ReadResult.Ok)
            {
                if (mainResult == ReadResult.Corrupt) KeepCorruptFile(path);
                datas = backup;
                status = GameDataLoadStatus.RecoveredFromBackup;
            }
            else
            {
                if (mainResult == ReadResult.Corrupt) KeepCorruptFile(path);
                datas = new Dictionary<string, byte[]>(INIT_SIZE);
                status = mainResult == ReadResult.Corrupt ? GameDataLoadStatus.ResetCorrupt : GameDataLoadStatus.NoData;
            }

            // Loaded data matches disk. Recovered data must be written back to the main file on next save.
            savedVersion = dataVersion;
            if (status == GameDataLoadStatus.RecoveredFromBackup || status == GameDataLoadStatus.ResetCorrupt)
            {
                MarkDirty();
            }

            LastLoadStatus = status;
            if (status == GameDataLoadStatus.RecoveredFromBackup || status == GameDataLoadStatus.ResetCorrupt)
            {
                Debug.LogWarning($"[GameData] Load {Path.GetFileName(path)}: {status}");
                try
                {
                    OnLoadRecovered?.Invoke(status);
                }
                catch (Exception handlerException)
                {
                    Debug.LogException(handlerException);
                }
            }
        }

        #endregion

        #region Public API

        public static bool IsInitialized => isInitialized;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ChangeProfile(int profile)
        {
            if (GameData.profile == profile) return;

            Save();
            GameData.profile = profile;
            Load();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool VerifyProfile(int profile)
        {
            return GameData.profile == profile;
        }

        /// <summary>
        /// Save data to disk if anything changed since the last save. Never throws on IO errors
        /// (disk full, permission...): see <see cref="TrySave"/> and <see cref="OnSaveFailed"/>.
        /// </summary>
        public static void Save()
        {
            TrySave();
        }

        /// <summary>
        /// Save data to disk atomically (write temp file, then replace the data file).
        /// </summary>
        /// <param name="force">Write even if nothing changed since the last save.</param>
        /// <returns>false if the write failed; the previous data file is left intact.</returns>
        public static bool TrySave(bool force = false)
        {
            OnSaveEvent?.Invoke();

            if (!force && !IsDirty) return true;

            string path = GetPath;
            string tmpPath = path + TMP_EXT;
            long version = dataVersion;
            long sequence = ++saveSequence;
            try
            {
                byte[] bytes = Serialize(datas);
                WriteTempFile(tmpPath, bytes);
                CommitTempFile(tmpPath, path);
                committedSequence = sequence;
                savedVersion = version;
                return true;
            }
            catch (Exception e) when (IsSaveIOException(e))
            {
                HandleSaveFailed(e, tmpPath);
                return false;
            }
        }


        /// <summary>
        /// Same as <see cref="Save"/> but writes the temp file asynchronously.
        /// The data snapshot is taken synchronously when called.
        /// </summary>
        public static async void SaveAsync()
        {
            OnSaveEvent?.Invoke();

            if (!IsDirty) return;

            string path = GetPath;
            long sequence = ++saveSequence;
            string tmpPath = $"{path}.{sequence}{TMP_EXT}";
            long version = dataVersion;
            int epoch = loadEpoch;
            pendingAsyncSaves++;
            try
            {
                byte[] bytes = Serialize(datas);
                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
                {
                    await fs.WriteAsync(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }

                // A newer save already reached disk: this snapshot is stale.
                if (sequence < committedSequence)
                {
                    TryDeleteFile(tmpPath);
                    return;
                }

                CommitTempFile(tmpPath, path);
                committedSequence = sequence;
                if (epoch == loadEpoch && version > savedVersion) savedVersion = version;
            }
            catch (Exception e) when (IsSaveIOException(e))
            {
                HandleSaveFailed(e, tmpPath);
            }
            catch (Exception e)
            {
                TryDeleteFile(tmpPath);
                Debug.LogException(e);
            }
            finally
            {
                pendingAsyncSaves--;
            }
        }

        /// <summary>
        /// Load data of the current profile. Never throws on missing/empty/corrupt files:
        /// falls back to the backup file, otherwise starts with empty data. See <see cref="LastLoadStatus"/>.
        /// </summary>
        public static void Load()
        {
            string path = GetPath;
            if (pendingAsyncSaves == 0) CleanupTempFiles(path);
            var mainResult = TryReadFile(path, out var loaded);
            ApplyLoaded(path, mainResult, loaded);
        }

        /// <summary>
        /// Same as <see cref="Load"/> but reads the file asynchronously.
        /// </summary>
        public static async void LoadAsync()
        {
            string path = GetPath;
            try
            {
                if (pendingAsyncSaves == 0) CleanupTempFiles(path);
                byte[] bytes = null;
                var mainResult = ReadResult.Missing;
                if (File.Exists(path))
                {
                    try
                    {
                        bytes = await File.ReadAllBytesAsync(path);
                        mainResult = bytes.Length == 0 ? ReadResult.Empty : ReadResult.Ok;
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[GameData] Can not read {Path.GetFileName(path)}: {e.Message}");
                        mainResult = ReadResult.Corrupt;
                    }
                }

                Dictionary<string, byte[]> loaded = null;
                if (mainResult == ReadResult.Ok)
                {
                    try
                    {
                        loaded = Deserialize<Dictionary<string, byte[]>>(bytes);
                        if (loaded == null) mainResult = ReadResult.Corrupt;
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[GameData] Can not deserialize {Path.GetFileName(path)}: {e.Message}");
                        mainResult = ReadResult.Corrupt;
                    }
                }

                ApplyLoaded(path, mainResult, loaded);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        /// <summary>
        ///
        /// </summary>
        /// <param name="key"></param>
        /// <param name="default">If value of <paramref name="key"/> can not be found or empty! will return the default value of data type!</param>
        /// <typeparam name="T"></typeparam>
        /// <returns></returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Get<T>(string key, T @default = default)
        {
            RequireNullCheck();

            datas.TryGetValue(key, out byte[] value);
            if (value == null || value.Length == 0) return @default;

            return Deserialize<T>(value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryGet<T>(string key, out T data)
        {
            RequireNullCheck();

            bool hasKey;
            if (datas.TryGetValue(key, out byte[] value))
            {
                data = Deserialize<T>(value);
                hasKey = true;
            }
            else
            {
                data = default;
                hasKey = false;
            }

            return hasKey;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Set<T>(string key, T data)
        {
            RequireNullCheck();
            byte[] bytes = Serialize(data);
            if (datas.TryGetValue(key, out byte[] current) && current != null &&
                current.AsSpan().SequenceEqual(bytes))
            {
                return;
            }

            datas[key] = bytes;
            MarkDirty();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HasKey(string key) => datas.ContainsKey(key);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeleteKey(string key)
        {
            if (datas.Remove(key)) MarkDirty();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeleteAll()
        {
            if (datas.Count == 0) return;
            datas.Clear();
            MarkDirty();
        }

        /// <summary>
        /// Delete data file of the current profile (and its backup/temp files).
        /// In-memory data is kept and will be written again on the next save.
        /// </summary>
        public static void DeleteFileData()
        {
            string path = GetPath;
            TryDeleteFile(path);
            TryDeleteFile(path + BAK_EXT);
            TryDeleteFile(path + CORRUPT_EXT);
            CleanupTempFiles(path);
            MarkDirty();
        }

        /// <summary>
        /// Get raw byte[] of all data of profile
        /// </summary>
        /// <returns></returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte[] Backup()
        {
            return SerializeAdapter.ToBinary(datas);
        }

        /// <summary>
        /// Load from byte[]
        /// </summary>
        /// <param name="bytes"></param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Restore(byte[] bytes)
        {
            datas = SerializeAdapter.FromBinary<Dictionary<string, byte[]>>(bytes);
            MarkDirty();
        }

        #endregion
    }
}
