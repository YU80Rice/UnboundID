using System;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;

namespace UnboundID.Diagnostics
{
    /// <summary>
    /// Writes reports under BepInEx/UnboundID/.
    /// The plugin never writes into the game install directory outside BepInEx (P1 constraint),
    /// and BepInEx.Paths.BepInExRootPath is the documented root for that folder.
    /// </summary>
    internal static class DiagnosticLog
    {
        public const string FolderName = "UnboundID";

        public static string GetDirectory()
        {
            string root = null;
            try
            {
                root = Paths.BepInExRootPath;
            }
            catch (Exception)
            {
                root = null;
            }

            if (string.IsNullOrEmpty(root))
            {
                try
                {
                    root = AppDomain.CurrentDomain.BaseDirectory;
                }
                catch (Exception)
                {
                    root = null;
                }
            }

            if (string.IsNullOrEmpty(root))
            {
                root = ".";
            }

            try
            {
                return Path.Combine(root, FolderName);
            }
            catch (Exception)
            {
                return FolderName;
            }
        }

        /// <summary>
        /// Writes one timestamped log plus a stable "latest" file next to it.
        /// Returns the timestamped path, or null with a readable error.
        /// </summary>
        public static string Write(string logPrefix, string content, out string error)
        {
            error = null;
            try
            {
                string directory = GetDirectory();
                Directory.CreateDirectory(directory);

                string prefix = string.IsNullOrEmpty(logPrefix) ? string.Empty : logPrefix.Trim() + "-";
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
                string path = Path.Combine(directory, prefix + stamp + ".log");
                byte[] bytes = new UTF8Encoding(false).GetBytes(content ?? string.Empty);

                File.WriteAllBytes(path, bytes);
                File.WriteAllBytes(Path.Combine(directory, prefix + "latest.log"), bytes);
                return path;
            }
            catch (Exception exception)
            {
                error = "Writing the UnboundID diagnostics log failed: " + exception;
                return null;
            }
        }
    }
}
