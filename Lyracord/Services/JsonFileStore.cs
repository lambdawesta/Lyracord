using System;
using System.IO;
using System.Text;
using Windows.Storage;

namespace Unicord.Universal.Services
{
    /// <summary>
    /// Small JSON files in the app's local folder, for data that can outgrow a LocalSettings value
    /// (one value there holds at most 8 KB, and a bigger save fails). Writes go to a temporary file first,
    /// so a crash or a suspend in the middle never leaves a half-written file behind.
    /// The files are a few kilobytes, so reads and writes are synchronous: a flush on suspend must finish.
    /// </summary>
    internal static class JsonFileStore
    {
        private const string Folder = "store";
        private static readonly object _sync = new object();

        private static string PathOf(string fileName)
        {
            var dir = Path.Combine(ApplicationData.Current.LocalFolder.Path, Folder);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, fileName);
        }

        /// <summary>The file's text, or null when there is none.</summary>
        public static string Read(string fileName)
        {
            try
            {
                lock (_sync)
                {
                    var path = PathOf(fileName);
                    if (File.Exists(path))
                        return File.ReadAllText(path, Encoding.UTF8);

                    // a write that stopped between deleting the old file and moving the new one in
                    var tmp = path + ".tmp";
                    if (File.Exists(tmp))
                        return File.ReadAllText(tmp, Encoding.UTF8);
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Файл данных: чтение " + fileName, ex);
            }
            return null;
        }

        /// <summary>Writes the text (an empty one deletes the file). Returns false when the write failed.</summary>
        public static bool Write(string fileName, string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                Delete(fileName);
                return true;
            }

            try
            {
                lock (_sync)
                {
                    var path = PathOf(fileName);
                    var tmp = path + ".tmp";
                    File.WriteAllText(tmp, text, new UTF8Encoding(false));
                    if (File.Exists(path))
                        File.Delete(path);
                    File.Move(tmp, path);
                }
                return true;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Файл данных: запись " + fileName, ex);
                return false;
            }
        }

        public static void Delete(string fileName)
        {
            try
            {
                lock (_sync)
                {
                    var path = PathOf(fileName);
                    if (File.Exists(path))
                        File.Delete(path);
                    if (File.Exists(path + ".tmp"))
                        File.Delete(path + ".tmp");
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Файл данных: удаление " + fileName, ex);
            }
        }

        /// <summary>
        /// Moves a value an older version kept in LocalSettings into the file, once: the setting is removed
        /// afterwards. Does nothing when the file already exists.
        /// </summary>
        public static string ReadWithLegacySetting(string fileName, string legacySettingsKey)
        {
            var text = Read(fileName);
            string legacy = null;
            try { legacy = App.LocalSettings.Read(legacySettingsKey, ""); }
            catch { }

            if (string.IsNullOrWhiteSpace(legacy))
                return text;

            if (text == null && !Write(fileName, legacy))
                return legacy; // keep the setting until the file can be written

            try { App.LocalSettings.TryDelete(legacySettingsKey); }
            catch { }
            return text ?? legacy;
        }
    }
}
