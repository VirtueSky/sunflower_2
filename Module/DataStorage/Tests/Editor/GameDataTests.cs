using System;
using System.IO;
using NUnit.Framework;

namespace VirtueSky.DataStorage.Tests
{
    /// <summary>
    /// Runs against a dedicated profile so the real editor data (data_0.dat) is not touched.
    /// </summary>
    public class GameDataTests
    {
        private const int TestProfile = 9731;
        private const string Key = "test_key";

        private static string MainPath =>
            Path.Combine(GameData.GetPersistentDataPath(), $"data_{TestProfile}.dat");

        private static string BakPath => MainPath + ".bak";
        private static string TmpPath => MainPath + ".tmp";
        private static string CorruptPath => MainPath + ".corrupt";

        private int originalProfile = -1;

        [SetUp]
        public void SetUp()
        {
            if (!GameData.VerifyProfile(0)) Assert.Ignore("GameData is not on profile 0, skip to avoid touching data.");
            originalProfile = 0;
            Directory.CreateDirectory(GameData.GetPersistentDataPath());
            DeleteTestFiles();
            GameData.ChangeProfile(TestProfile);
            GameData.DeleteAll();
        }

        [TearDown]
        public void TearDown()
        {
            if (originalProfile < 0) return;
            GameData.DeleteAll();
            GameData.ChangeProfile(originalProfile);
            DeleteTestFiles();
        }

        private static void DeleteTestFiles()
        {
            if (Directory.Exists(TmpPath)) Directory.Delete(TmpPath, true);
            foreach (var file in Directory.GetFiles(GameData.GetPersistentDataPath(), $"data_{TestProfile}.dat*"))
            {
                File.Delete(file);
            }
        }

        private static void SaveValue(int value)
        {
            GameData.Set(Key, value);
            Assert.IsTrue(GameData.TrySave());
        }

        [Test]
        public void Save_ThenLoad_RoundTrips()
        {
            SaveValue(42);

            GameData.Load();

            Assert.AreEqual(42, GameData.Get(Key, -1));
            Assert.AreEqual(GameDataLoadStatus.Loaded, GameData.LastLoadStatus);
        }

        [Test]
        public void Save_LeavesNoTempFile()
        {
            SaveValue(1);
            SaveValue(2);

            Assert.IsFalse(File.Exists(TmpPath));
            Assert.AreEqual(0, Directory.GetFiles(GameData.GetPersistentDataPath(), $"data_{TestProfile}.dat*.tmp").Length);
        }

        [Test]
        public void Save_WithoutChanges_DoesNotWrite()
        {
            SaveValue(1);
            File.Delete(MainPath);

            Assert.IsTrue(GameData.TrySave());
            Assert.IsFalse(File.Exists(MainPath), "Nothing changed, file must not be rewritten");

            GameData.Set(Key, 1); // same value -> still not dirty
            Assert.IsTrue(GameData.TrySave());
            Assert.IsFalse(File.Exists(MainPath), "Setting the same value must not mark data dirty");

            GameData.Set(Key, 2);
            Assert.IsTrue(GameData.TrySave());
            Assert.IsTrue(File.Exists(MainPath));
        }

        [Test]
        public void ForceSave_WritesWithoutChanges()
        {
            SaveValue(1);
            File.Delete(MainPath);

            Assert.IsTrue(GameData.TrySave(force: true));
            Assert.IsTrue(File.Exists(MainPath));
        }

        [Test]
        public void Save_KeepsPreviousFileAsBackup()
        {
            SaveValue(1);
            SaveValue(2);

            Assert.IsTrue(File.Exists(BakPath));
            File.Delete(MainPath);

            GameData.Load();

            Assert.AreEqual(1, GameData.Get(Key, -1));
            Assert.AreEqual(GameDataLoadStatus.RecoveredFromBackup, GameData.LastLoadStatus);
        }

        [Test]
        public void Load_EmptyMainFile_RecoversFromBackup()
        {
            SaveValue(1);
            SaveValue(2);
            File.WriteAllBytes(MainPath, Array.Empty<byte>()); // truncated by a failed write

            GameDataLoadStatus? raised = null;
            Action<GameDataLoadStatus> handler = s => raised = s;
            GameData.OnLoadRecovered += handler;
            try
            {
                GameData.Load();
            }
            finally
            {
                GameData.OnLoadRecovered -= handler;
            }

            Assert.AreEqual(1, GameData.Get(Key, -1));
            Assert.AreEqual(GameDataLoadStatus.RecoveredFromBackup, raised);

            // Recovered data is written back to the main file on next save.
            Assert.IsTrue(GameData.TrySave());
            GameData.Load();
            Assert.AreEqual(GameDataLoadStatus.Loaded, GameData.LastLoadStatus);
            Assert.AreEqual(1, GameData.Get(Key, -1));
        }

        [Test]
        public void Load_CorruptMainFile_WithoutBackup_ResetsAndKeepsCorruptCopy()
        {
            GameData.Set(Key, new string('x', 256));
            Assert.IsTrue(GameData.TrySave());
            byte[] valid = File.ReadAllBytes(MainPath);
            byte[] truncated = new byte[valid.Length / 2];
            Array.Copy(valid, truncated, truncated.Length);
            File.WriteAllBytes(MainPath, truncated);

            Assert.DoesNotThrow(GameData.Load);

            Assert.AreEqual(GameDataLoadStatus.ResetCorrupt, GameData.LastLoadStatus);
            Assert.IsFalse(GameData.HasKey(Key));
            Assert.IsTrue(File.Exists(CorruptPath));
            Assert.IsFalse(File.Exists(MainPath));
        }

        [Test]
        public void Load_MissingFile_IsNoDataAndCreatesNothing()
        {
            GameData.Load();

            Assert.AreEqual(GameDataLoadStatus.NoData, GameData.LastLoadStatus);
            Assert.IsFalse(File.Exists(MainPath));
        }

        [Test]
        public void Load_RemovesLeftoverTempFiles()
        {
            File.WriteAllBytes(TmpPath, new byte[] { 1, 2, 3 });
            File.WriteAllBytes(MainPath + ".5.tmp", new byte[] { 1, 2, 3 });

            GameData.Load();

            Assert.IsFalse(File.Exists(TmpPath));
            Assert.IsFalse(File.Exists(MainPath + ".5.tmp"));
        }

        [Test]
        public void Save_WriteFails_ReturnsFalse_KeepsOldFile_AndRetriesLater()
        {
            SaveValue(1);
            byte[] before = File.ReadAllBytes(MainPath);
            Directory.CreateDirectory(TmpPath); // temp file can not be created -> simulated IO failure

            Exception raised = null;
            Action<Exception> handler = e => raised = e;
            GameData.OnSaveFailed += handler;
            bool result;
            try
            {
                GameData.Set(Key, 2);
                result = GameData.TrySave();
            }
            finally
            {
                GameData.OnSaveFailed -= handler;
            }

            Assert.IsFalse(result);
            Assert.IsNotNull(raised);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(MainPath), "Previous data file must stay intact");

            Directory.Delete(TmpPath);
            Assert.IsTrue(GameData.TrySave(), "Data must still be dirty and saved on retry");
            GameData.Load();
            Assert.AreEqual(2, GameData.Get(Key, -1));
        }

        [Test]
        public void DeleteFileData_RemovesMainBackupAndTemp()
        {
            SaveValue(1);
            SaveValue(2);
            File.WriteAllBytes(TmpPath, new byte[] { 1 });

            GameData.DeleteFileData();

            Assert.IsFalse(File.Exists(MainPath));
            Assert.IsFalse(File.Exists(BakPath));
            Assert.IsFalse(File.Exists(TmpPath));
        }
    }
}
