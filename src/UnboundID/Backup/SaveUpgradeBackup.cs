using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace UnboundID.Backup
{
    /// <summary>
    /// Outcome status of a pre-upgrade save backup attempt.
    /// </summary>
    internal enum BackupStatus
    {
        Created = 0,
        AlreadyBackedUp = 1,
        TargetAlreadyExists = 2,
        SourceNotFound = 3,
        InvalidPath = 4,
        TargetNotWritable = 5,
        IoError = 6
    }

    /// <summary>
    /// Explicit result returned by <see cref="SaveUpgradeBackup"/>.
    /// When <see cref="Success"/> is false, the caller MUST abort upgrading the primary save file
    /// so the original save stays byte-for-byte untouched.
    /// </summary>
    internal sealed class BackupResult
    {
        public bool Success;
        public bool CreatedNewBackup;
        public BackupStatus Status;
        public string SourceFilePath = string.Empty;
        public string BackupFilePath = string.Empty;
        public long BytesCopied;
        public string Error = string.Empty;
    }

    /// <summary>
    /// R5 first-upgrade raw save backup core.
    /// Guarantees a byte-for-byte identical copy before any legacy save is upgraded for the first time,
    /// never overwrites or duplicates an existing backup on subsequent upgrades, and never touches
    /// the primary save file when backup creation fails.
    ///
    /// Seam notes (for B1 / task-11 integration):
    ///   - Expected save hook seam: call <see cref="EnsureFirstUpgradeBackup"/> in the Harmony prefix
    ///     of <c>PlayerInventory.save</c> (and container/vehicle/barricade save writers when writing
    ///     upgraded UBID payloads to disk) *before* writing upgraded bytes.
    ///   - Pass <see cref="GetDefaultBackupDirectory"/> rooted under <c>DiagnosticLog.GetDirectory()</c>
    ///     (BepInEx/UnboundID/FirstUpgradeBackups) so the player's save folder structure is never altered.
    ///   - If <see cref="BackupResult.Success"/> is false, the B1 save patch MUST skip upgrading and
    ///     leave the original save file unmodified.
    /// </summary>
    internal static class SaveUpgradeBackup
    {
        public const string BackupFolderName = "FirstUpgradeBackups";
        private const int CopyBufferSize = 65536;

        /// <summary>
        /// Computes the default plugin-owned backup directory under <paramref name="pluginDataDirectory"/>.
        /// Expected to be called with <c>DiagnosticLog.GetDirectory()</c> by B1 save hooks.
        /// </summary>
        public static string GetDefaultBackupDirectory(string pluginDataDirectory)
        {
            if (string.IsNullOrWhiteSpace(pluginDataDirectory))
            {
                return BackupFolderName;
            }

            try
            {
                return Path.Combine(pluginDataDirectory, BackupFolderName);
            }
            catch (Exception)
            {
                return BackupFolderName;
            }
        }

        /// <summary>
        /// Computes a deterministic backup file path inside <paramref name="backupDirectory"/> for
        /// <paramref name="sourceFilePath"/> so distinct saves with identical filenames (e.g. Inventory.dat)
        /// never collide, while repeated upgrades of the same save resolve to the exact same backup path.
        /// </summary>
        public static string GetBackupFilePath(string sourceFilePath, string backupDirectory)
        {
            string fullSource = Path.GetFullPath(sourceFilePath);
            string fullDir = Path.GetFullPath(backupDirectory);
            string fileName = Path.GetFileName(fullSource);
            if (string.IsNullOrEmpty(fileName))
            {
                throw new ArgumentException("Source file path has no file name.", "sourceFilePath");
            }

            string pathTag = ComputeShortPathHash(fullSource);
            return Path.Combine(fullDir, fileName + "." + pathTag + ".unboundid.bak");
        }

        /// <summary>
        /// Idempotent first-upgrade backup seam intended to be invoked before upgrading a save file.
        ///   - First call: creates a verified byte-for-byte identical copy (<see cref="BackupStatus.Created"/>).
        ///   - Subsequent calls for the same save: leaves the original backup untouched and does not
        ///     create duplicate backups (<see cref="BackupStatus.AlreadyBackedUp"/>).
        ///   - Failure (invalid path, missing source, unwritable target, I/O error): returns
        ///     <see cref="BackupResult.Success"/> = false without modifying a single byte of <paramref name="sourceFilePath"/>.
        /// </summary>
        public static BackupResult EnsureFirstUpgradeBackup(string sourceFilePath, string backupDirectory)
        {
            BackupResult result = new BackupResult();
            string sourceError;
            string fullSource;
            if (!TryValidateFilePath(sourceFilePath, "source", out fullSource, out sourceError))
            {
                return Fail(result, BackupStatus.InvalidPath, sourceFilePath, string.Empty, sourceError);
            }

            result.SourceFilePath = fullSource;

            string dirError;
            string fullDir;
            if (!TryValidateDirectoryPath(backupDirectory, out fullDir, out dirError))
            {
                return Fail(result, BackupStatus.InvalidPath, fullSource, string.Empty, dirError);
            }

            if (!File.Exists(fullSource))
            {
                return Fail(result, BackupStatus.SourceNotFound, fullSource, string.Empty,
                    "source save file does not exist: " + fullSource);
            }

            string backupPath;
            try
            {
                backupPath = GetBackupFilePath(fullSource, fullDir);
            }
            catch (Exception exception)
            {
                return Fail(result, BackupStatus.InvalidPath, fullSource, string.Empty, exception.Message);
            }

            result.BackupFilePath = backupPath;

            if (File.Exists(fullDir))
            {
                return Fail(result, BackupStatus.TargetNotWritable, fullSource, backupPath,
                    "backup directory path is blocked by an existing file: " + fullDir);
            }

            if (Directory.Exists(backupPath))
            {
                return Fail(result, BackupStatus.TargetNotWritable, fullSource, backupPath,
                    "backup file path is blocked by an existing directory: " + backupPath);
            }

            if (File.Exists(backupPath))
            {
                try
                {
                    FileInfo info = new FileInfo(backupPath);
                    result.Success = true;
                    result.CreatedNewBackup = false;
                    result.Status = BackupStatus.AlreadyBackedUp;
                    result.BytesCopied = info.Length;
                    return result;
                }
                catch (Exception exception)
                {
                    return Fail(result, BackupStatus.IoError, fullSource, backupPath,
                        "failed to inspect existing backup '" + backupPath + "': " + exception.Message);
                }
            }

            return CopyExactAtomically(fullSource, fullDir, backupPath, true);
        }

        /// <summary>
        /// Strict one-shot backup primitive: writes a byte-for-byte copy of <paramref name="sourceFilePath"/>
        /// to <paramref name="backupFilePath"/>, failing with <see cref="BackupStatus.TargetAlreadyExists"/>
        /// if <paramref name="backupFilePath"/> already exists. Never modifies <paramref name="sourceFilePath"/>
        /// and never throws to the caller.
        /// </summary>
        public static BackupResult TryCreateBackup(string sourceFilePath, string backupFilePath)
        {
            BackupResult result = new BackupResult();
            string sourceError;
            string fullSource;
            if (!TryValidateFilePath(sourceFilePath, "source", out fullSource, out sourceError))
            {
                return Fail(result, BackupStatus.InvalidPath, sourceFilePath, backupFilePath, sourceError);
            }

            string targetError;
            string fullTarget;
            if (!TryValidateFilePath(backupFilePath, "backup", out fullTarget, out targetError))
            {
                return Fail(result, BackupStatus.InvalidPath, fullSource, backupFilePath, targetError);
            }

            result.SourceFilePath = fullSource;
            result.BackupFilePath = fullTarget;

            if (!File.Exists(fullSource))
            {
                return Fail(result, BackupStatus.SourceNotFound, fullSource, fullTarget,
                    "source save file does not exist: " + fullSource);
            }

            if (Directory.Exists(fullTarget))
            {
                return Fail(result, BackupStatus.TargetNotWritable, fullSource, fullTarget,
                    "backup file path is an existing directory: " + fullTarget);
            }

            if (File.Exists(fullTarget))
            {
                return Fail(result, BackupStatus.TargetAlreadyExists, fullSource, fullTarget,
                    "backup target already exists and will not be overwritten: " + fullTarget);
            }

            string targetDir = Path.GetDirectoryName(fullTarget);
            if (string.IsNullOrEmpty(targetDir))
            {
                return Fail(result, BackupStatus.InvalidPath, fullSource, fullTarget,
                    "backup target path has no parent directory: " + fullTarget);
            }

            if (File.Exists(targetDir))
            {
                return Fail(result, BackupStatus.TargetNotWritable, fullSource, fullTarget,
                    "backup parent directory is blocked by an existing file: " + targetDir);
            }

            return CopyExactAtomically(fullSource, targetDir, fullTarget, false);
        }

        private static BackupResult CopyExactAtomically(
            string fullSource,
            string fullTargetDir,
            string fullBackupPath,
            bool treatConcurrentTargetAsAlreadyBackedUp)
        {
            BackupResult result = new BackupResult();
            result.SourceFilePath = fullSource;
            result.BackupFilePath = fullBackupPath;

            string tempPath = fullBackupPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                Directory.CreateDirectory(fullTargetDir);

                long copied = 0;
                long expectedLength;
                byte[] buffer = new byte[CopyBufferSize];

                using (FileStream readStream = new FileStream(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    expectedLength = readStream.Length;
                    using (FileStream writeStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        int read;
                        while ((read = readStream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            writeStream.Write(buffer, 0, read);
                            copied += read;
                        }
                        writeStream.Flush(true);
                    }
                }

                if (copied != expectedLength)
                {
                    TryDeleteQuietly(tempPath);
                    return Fail(result, BackupStatus.IoError, fullSource, fullBackupPath,
                        "byte count mismatch during backup copy (" + copied + " vs " + expectedLength + ")");
                }

                if (File.Exists(fullBackupPath))
                {
                    TryDeleteQuietly(tempPath);
                    if (treatConcurrentTargetAsAlreadyBackedUp)
                    {
                        result.Success = true;
                        result.CreatedNewBackup = false;
                        result.Status = BackupStatus.AlreadyBackedUp;
                        result.BytesCopied = new FileInfo(fullBackupPath).Length;
                        return result;
                    }

                    return Fail(result, BackupStatus.TargetAlreadyExists, fullSource, fullBackupPath,
                        "backup target already exists: " + fullBackupPath);
                }

                File.Move(tempPath, fullBackupPath);

                result.Success = true;
                result.CreatedNewBackup = true;
                result.Status = BackupStatus.Created;
                result.BytesCopied = copied;
                return result;
            }
            catch (UnauthorizedAccessException exception)
            {
                TryDeleteQuietly(tempPath);
                return Fail(result, BackupStatus.TargetNotWritable, fullSource, fullBackupPath,
                    "backup target is not writable: " + exception.Message);
            }
            catch (IOException exception)
            {
                TryDeleteQuietly(tempPath);
                if (File.Exists(fullBackupPath))
                {
                    if (treatConcurrentTargetAsAlreadyBackedUp)
                    {
                        result.Success = true;
                        result.CreatedNewBackup = false;
                        result.Status = BackupStatus.AlreadyBackedUp;
                        result.BytesCopied = new FileInfo(fullBackupPath).Length;
                        return result;
                    }

                    return Fail(result, BackupStatus.TargetAlreadyExists, fullSource, fullBackupPath,
                        "backup target already exists: " + fullBackupPath);
                }

                BackupStatus status = File.Exists(fullTargetDir) || Directory.Exists(fullBackupPath)
                    ? BackupStatus.TargetNotWritable
                    : BackupStatus.IoError;
                return Fail(result, status, fullSource, fullBackupPath,
                    "backup I/O failure: " + exception.Message);
            }
            catch (Exception exception)
            {
                TryDeleteQuietly(tempPath);
                return Fail(result, BackupStatus.IoError, fullSource, fullBackupPath,
                    "backup failed (" + exception.GetType().Name + "): " + exception.Message);
            }
        }

        private static BackupResult Fail(
            BackupResult result,
            BackupStatus status,
            string sourcePath,
            string backupPath,
            string error)
        {
            result.Success = false;
            result.CreatedNewBackup = false;
            result.Status = status;
            result.SourceFilePath = sourcePath ?? string.Empty;
            result.BackupFilePath = backupPath ?? string.Empty;
            result.BytesCopied = 0;
            result.Error = error ?? "backup failed";
            UnboundIDPlugin.SafeLogWarning("SaveUpgradeBackup failed [" + status + "]: " + result.Error);
            return result;
        }

        private static bool TryValidateFilePath(string path, string role, out string fullPath, out string error)
        {
            fullPath = string.Empty;
            if (!HasLegalPathSyntax(path, role, out error))
            {
                return false;
            }

            try
            {
                fullPath = Path.GetFullPath(path);
                if (string.IsNullOrEmpty(Path.GetFileName(fullPath)))
                {
                    error = role + " file path does not specify a file name";
                    return false;
                }
                return true;
            }
            catch (Exception exception)
            {
                error = role + " file path is invalid: " + exception.Message;
                return false;
            }
        }

        private static bool TryValidateDirectoryPath(string path, out string fullPath, out string error)
        {
            fullPath = string.Empty;
            if (!HasLegalPathSyntax(path, "backup directory", out error))
            {
                return false;
            }

            try
            {
                fullPath = Path.GetFullPath(path);
                return true;
            }
            catch (Exception exception)
            {
                error = "backup directory path is invalid: " + exception.Message;
                return false;
            }
        }

        private static bool HasLegalPathSyntax(string path, string role, out string error)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                error = role + " path is null or empty";
                return false;
            }

            char[] invalidChars = Path.GetInvalidPathChars();
            for (int index = 0; index < invalidChars.Length; index++)
            {
                if (path.IndexOf(invalidChars[index]) >= 0)
                {
                    error = role + " path contains illegal character";
                    return false;
                }
            }

            error = null;
            return true;
        }

        private static string ComputeShortPathHash(string fullSourcePath)
        {
            string normalized = fullSourcePath.Replace('\\', '/').ToUpperInvariant();
            byte[] utf8 = Encoding.UTF8.GetBytes(normalized);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(utf8);
                StringBuilder hex = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                {
                    hex.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }
                return hex.ToString();
            }
        }

        private static void TryDeleteQuietly(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
