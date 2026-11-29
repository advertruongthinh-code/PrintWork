using System;
using System.IO;
using System.Text;

namespace PrintWork.Deployer.Core.Services
{
    /// <summary>Writes a small text file so a crash or a second reader never sees half of it: temp file, flush to disk, then replace.</summary>
    public static class AtomicFile
    {
        public static void WriteAllText(string path, string content)
        {
            if (path is null)
            {
                throw new ArgumentNullException(nameof(path));
            }

            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(content);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            File.Replace(temp, path, null);
                        }
                        else
                        {
                            File.Move(temp, path);
                        }

                        return;
                    }
                    catch (Exception ex) when (attempt < 4 && (ex is IOException || ex is UnauthorizedAccessException))
                    {
                        // A virus scanner can hold the file for a moment.
                        System.Threading.Thread.Sleep(50 * attempt);
                    }
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // A leftover temp file must not hide the real result.
                }
            }
        }
    }
}
