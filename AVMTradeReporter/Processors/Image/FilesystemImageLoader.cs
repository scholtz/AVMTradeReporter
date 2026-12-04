namespace AVMTradeReporter.Processors.Image
{
    public class FilesystemImageLoader
    {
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
        /// with a week-long browser cache header) a half-written file, and two concurrent writers can't fail each
        /// other with a sharing violation.
        /// </summary>
        public async Task SaveImageAsync(string imageName, byte[] imageData)
        {
            var filePath = Path.Combine(_imageDirectory, imageName);
            Directory.CreateDirectory(Path.GetDirectoryName(filePath) ?? string.Empty);
            var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(tempPath, imageData);
                File.Move(tempPath, filePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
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
