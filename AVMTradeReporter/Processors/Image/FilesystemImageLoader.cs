namespace AVMTradeReporter.Processors.Image
{
    public class FilesystemImageLoader
    {
        /// <summary>Subfolder (on the same volume, so the rename stays atomic) that holds in-progress writes.</summary>
        public const string TempFolderName = ".tmp";

        private readonly string _imageDirectory;
        public FilesystemImageLoader(string imageDirectory)
        {
            _imageDirectory = imageDirectory;
        }
        public async Task<byte[]> LoadImageAsync(string imageName, CancellationToken cancellationToken)
        {
            try
            {
                var filePath = Path.Combine(_imageDirectory, imageName);
                if (!File.Exists(filePath))
                {
                    return Array.Empty<byte>();
                }
                return await File.ReadAllBytesAsync(filePath, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return Array.Empty<byte>();
            }
        }

        /// <summary>
        /// Writes via a unique temp file + rename, so concurrent requests for the same icon never observe (and serve,
        /// with a week-long browser cache header) a half-written file. Never throws: the cache is best-effort, and a
        /// failed write (full volume, a target locked by a concurrent reader on Windows, ...) must not fail a request
        /// that already has its image. Returns whether the file was written. Temp files orphaned by a killed pod are
        /// removed by <see cref="SweepTempFiles"/>.
        /// </summary>
        public async Task<bool> SaveImageAsync(string imageName, byte[] imageData)
        {
            var filePath = Path.Combine(_imageDirectory, imageName);
            var tempDirectory = Path.Combine(_imageDirectory, TempFolderName);
            var tempPath = Path.Combine(tempDirectory, $"{Path.GetFileName(imageName)}.{Guid.NewGuid():N}.tmp");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath) ?? _imageDirectory);
                Directory.CreateDirectory(tempDirectory);
                await File.WriteAllBytesAsync(tempPath, imageData);
                File.Move(tempPath, filePath, overwrite: true);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // left for SweepTempFiles
                }
            }
        }

        /// <summary>
        /// Deletes in-progress write files older than <paramref name="olderThan"/> - leftovers of a pod killed
        /// between write and rename. Best-effort.
        /// </summary>
        public void SweepTempFiles(TimeSpan olderThan)
        {
            try
            {
                var tempDirectory = Path.Combine(_imageDirectory, TempFolderName);
                if (!Directory.Exists(tempDirectory))
                {
                    return;
                }
                var cutoff = DateTime.UtcNow - olderThan;
                foreach (var file in Directory.EnumerateFiles(tempDirectory, "*.tmp"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                        {
                            File.Delete(file);
                        }
                    }
                    catch
                    {
                        // best-effort
                    }
                }
            }
            catch
            {
                // best-effort
            }
        }

        /// <summary>Best-effort delete.</summary>
        public void Delete(string imageName)
        {
            try
            {
                File.Delete(Path.Combine(_imageDirectory, imageName));
            }
            catch
            {
                // best-effort
            }
        }

        public DateTime? GetLastWriteTimeUtc(string imageName)
        {
            try
            {
                var filePath = Path.Combine(_imageDirectory, imageName);
                return File.Exists(filePath) ? File.GetLastWriteTimeUtc(filePath) : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Moves the file's modification time, which is the cache's only freshness record. Best-effort: a failure
        /// only means the next request retries the upstream lookup sooner.
        /// </summary>
        public void SetLastWriteTimeUtc(string imageName, DateTime lastWriteUtc)
        {
            try
            {
                var filePath = Path.Combine(_imageDirectory, imageName);
                if (File.Exists(filePath))
                {
                    File.SetLastWriteTimeUtc(filePath, lastWriteUtc);
                }
            }
            catch
            {
                // best-effort, see summary
            }
        }
    }
}
