using Microsoft.EntityFrameworkCore;
using WrapperApi.Data;
using WrapperApi.Models;

namespace WrapperApi.Services
{
    public static class FileService
    {
        public static string ResolveSourceJobFile(string sourceFilePath, string inputDir)
        {
            if (!File.Exists(sourceFilePath))
                throw new FileNotFoundException($"Source job output file not found: {sourceFilePath}");

            var ext = Path.GetExtension(sourceFilePath);
            var fileName = $"{Guid.NewGuid()}{ext}";
            var destPath = Path.Combine(inputDir, fileName);

            File.Copy(sourceFilePath, destPath);

            return fileName;
        }

        /// <summary>
        /// Whether a job other than this one and its own child jobs uses the same files.
        /// Pass the IDs of jobs that are being deleted together to leave them out.
        /// </summary>
        public static Task<bool> IsUsedByAnotherJobAsync(DataContext db, Job job, IReadOnlyCollection<int>? ignoredIds = null)
        {
            var childPrefix = $"{job.JobId ?? job.Id.ToString()}-";
            ignoredIds ??= Array.Empty<int>();
            return db.Jobs.AnyAsync(j => j.FileName == job.FileName
                && j.Id != job.Id
                && !ignoredIds.Contains(j.Id)
                && (j.JobId == null || !j.JobId.StartsWith(childPrefix)));
        }

        public static bool DeleteInputFile(string inputDir, string fileName)
        {
            var inputPath = Path.Combine(inputDir, fileName);

            if (File.Exists(inputPath))
            {
                try
                {
                    File.Delete(inputPath);
                    return true;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WARN] Failed to delete input file {inputPath}: {ex.Message}");
                }
            }

            return false;
        }

        public static int DeleteMatchingOutputDirs(string outputDir, string fileName)
        {
            int deleted = 0;

            // Strip extension
            var baseFileName = Path.GetFileNameWithoutExtension(fileName);
            if (string.IsNullOrWhiteSpace(baseFileName) || !Directory.Exists(outputDir))
                return 0;

            // Results are in "{name}"; older jobs used "{name}_{timestamp}"
            var pattern = $"{baseFileName}_";

            var matchingDirs = Directory.GetDirectories(outputDir)
                .Where(d => Path.GetFileName(d) == baseFileName
                    || Path.GetFileName(d).StartsWith(pattern, StringComparison.Ordinal));

            foreach (var dir in matchingDirs)
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                    deleted++;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WARN] Failed to delete output dir {dir}: {ex.Message}");
                }
            }

            return deleted;
        }
    }
}
