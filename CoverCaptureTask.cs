using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AdaptiveCoverCapture
{
    public class CoverCaptureTask : IScheduledTask
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IProviderManager _providerManager;
        private readonly IFileSystem _fileSystem;

        public CoverCaptureTask(ILogManager logManager, ILibraryManager libraryManager,
            IProviderManager providerManager, IFileSystem fileSystem)
        {
            _logger = logManager.GetLogger("自适应封面补全");
            _libraryManager = libraryManager;
            _providerManager = providerManager;
            _fileSystem = fileSystem;
        }

        public string Name => "自适应补全视频封面";
        public string Key => "AdaptiveCoverCaptureTask";
        public string Category => "自适应封面补全";
        public string Description => "自适应截取缺失或失效的 Primary 封面，并保存到 Emby 内部 metadata。";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return Array.Empty<TaskTriggerInfo>();
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var options = Plugin.Instance.CurrentOptions;
            if (!options.Enabled)
            {
                _logger.Info("任务已跳过：插件未启用。");
                progress.Report(100);
                return;
            }

            var positions = ParsePositions(options.CapturePositions).ToArray();
            var items = FetchVideoItems(options).Where(i => NeedsCover(i, options)).ToList();
            _logger.Info($"待处理视频数量：{items.Count}，速度模式：{options.SpeedMode}，截图位置：{string.Join(",", positions)}");

            var limiter = new AdaptiveLimiter(options.SpeedMode);
            var completed = 0;
            var success = 0;
            var failed = 0;
            var skipped = 0;

            while (completed < items.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await limiter.WaitIfNeeded(cancellationToken).ConfigureAwait(false);

                var batchSize = Math.Max(1, Math.Min(limiter.CurrentConcurrency, items.Count - completed));
                var batch = items.Skip(completed).Take(batchSize).ToList();
                var results = await Task.WhenAll(batch.Select(item =>
                    ProcessItem(item, options, positions, cancellationToken))).ConfigureAwait(false);

                foreach (var result in results)
                {
                    if (result.Success)
                    {
                        success += 1;
                        if (result.FailureKind == CaptureFailureKind.Normal)
                            limiter.ReportSuccess();
                        else
                            limiter.ReportFailure(result.FailureKind);
                    }
                    else if (result.Skipped)
                    {
                        skipped += 1;
                    }
                    else
                    {
                        failed += 1;
                        limiter.ReportFailure(result.FailureKind);
                    }
                }

                completed += batch.Count;
                progress.Report(items.Count == 0 ? 100 : completed * 100.0 / items.Count);
                _logger.Info($"进度 {completed}/{items.Count}，成功 {success}，失败 {failed}，跳过 {skipped}，当前并发 {limiter.CurrentConcurrency}");
            }

            FolderFallbackResult folderResult = null;
            if (options.FillFolderPrimary)
            {
                folderResult = await FillFolderCovers(options, cancellationToken).ConfigureAwait(false);
            }

            progress.Report(100);
            if (folderResult == null)
            {
                _logger.Info($"任务完成：视频成功 {success}，失败 {failed}，跳过 {skipped}；文件夹封面兜底未启用");
            }
            else
            {
                _logger.Info($"任务完成：视频成功 {success}，失败 {failed}，跳过 {skipped}；文件夹成功 {folderResult.Success}，失败 {folderResult.Failed}，仍缺 {folderResult.Remaining}");
            }
        }

        private List<BaseItem> FetchVideoItems(PluginOptions options)
        {
            var query = BuildScopedQuery(options);
            query.MediaTypes = new[] { MediaType.Video };
            return _libraryManager.GetItemList(query).ToList();
        }

        private List<BaseItem> FetchScopedItems(PluginOptions options)
        {
            return _libraryManager.GetItemList(BuildScopedQuery(options))
                .Where(item => !string.IsNullOrWhiteSpace(item.Path))
                .ToList();
        }

        private InternalItemsQuery BuildScopedQuery(PluginOptions options)
        {
            var libraryIds = SplitCsv(options.LibraryIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var topParentIds = SplitCsv(options.LibraryIds)
                .Select(id => long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0)
                .Where(id => id > 0)
                .ToArray();
            var libraries = _libraryManager.GetVirtualFolders()
                .Where(folder => libraryIds.Count == 0 ||
                                 libraryIds.Contains(folder.Id) ||
                                 libraryIds.Contains(folder.ItemId))
                .ToList();

            var paths = libraries.SelectMany(folder => folder.Locations ?? Array.Empty<string>())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path.EndsWith(Path.DirectorySeparatorChar.ToString()) ? path : path + Path.DirectorySeparatorChar)
                .ToArray();

            var query = new InternalItemsQuery
            {
                HasPath = true,
                Recursive = true
            };

            if (topParentIds.Length > 0) query.TopParentIds = topParentIds;
            if (paths.Length > 0) query.PathStartsWithAny = paths;

            return query;
        }

        private bool NeedsCover(BaseItem item, PluginOptions options)
        {
            if (options.OnlyStrm && !string.Equals(Path.GetExtension(item.Path), ".strm", StringComparison.OrdinalIgnoreCase))
                return false;

            var keywords = SplitCsv(options.ExcludeKeywords);
            if (keywords.Any(keyword =>
                    (item.Name?.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                    (item.Path?.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0))
                return false;

            if (!item.HasImage(ImageType.Primary)) return true;
            if (!options.RepairBrokenPrimary) return false;

            var image = item.GetImageInfo(ImageType.Primary, 0);
            return image != null && !string.IsNullOrWhiteSpace(image.Path) && !_fileSystem.FileExists(image.Path);
        }

        private async Task<CaptureResult> ProcessItem(BaseItem item, PluginOptions options, int[] positions,
            CancellationToken cancellationToken)
        {
            var source = ResolveInput(item);
            if (string.IsNullOrWhiteSpace(source))
            {
                _logger.Warn($"跳过：无法解析视频源 {item.Name} {item.Path}");
                return CaptureResult.Skip();
            }

            var tempPath = Path.Combine(Path.GetTempPath(), $"adaptive-cover-{item.InternalId}-{Guid.NewGuid():N}.jpg");
            try
            {
                var lastFailureKind = CaptureFailureKind.Normal;
                foreach (var position in positions)
                {
                    var seek = SeekFor(item, position);
                    var ffmpeg = await RunFfmpeg(options.FfmpegPath, source, seek, tempPath, cancellationToken)
                        .ConfigureAwait(false);

                    if (ffmpeg.Success && IsValidJpeg(tempPath))
                    {
                        var workItem = _libraryManager.GetItemById(item.InternalId) ?? item;
                        var libraryOptions = _libraryManager.GetLibraryOptions(workItem);
                        var directoryService = new DirectoryService(_logger, _fileSystem);
                        await _providerManager.SaveImage(workItem, libraryOptions, tempPath, ImageType.Primary,
                                null, Array.Empty<long>(), directoryService, true, cancellationToken)
                            .ConfigureAwait(false);
                        _libraryManager.UpdateImages(workItem);
                        workItem.UpdateToRepository(ItemUpdateType.ImageUpdate);
                        _logger.Info($"封面已保存：{item.Name}，截图位置 {position}%");
                        return CaptureResult.Ok();
                    }

                    _logger.Warn($"截图失败：{item.Name}，位置 {position}%，{ffmpeg.Error}");
                    lastFailureKind = ffmpeg.FailureKind;
                    if (ffmpeg.FailureKind == CaptureFailureKind.Blocked)
                    {
                        return await TryFallbackVideoCover(item, options, ffmpeg.FailureKind, cancellationToken)
                            .ConfigureAwait(false)
                            ? CaptureResult.Ok(ffmpeg.FailureKind)
                            : CaptureResult.Fail(ffmpeg.FailureKind);
                    }
                }

                return await TryFallbackVideoCover(item, options, lastFailureKind, cancellationToken)
                    .ConfigureAwait(false)
                    ? CaptureResult.Ok(lastFailureKind)
                    : CaptureResult.Fail(lastFailureKind);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                _logger.Error($"处理失败：{item.Name} - {error.Message}");
                var kind = Classify(error.Message);
                return await TryFallbackVideoCover(item, options, kind, cancellationToken)
                    .ConfigureAwait(false)
                    ? CaptureResult.Ok(kind)
                    : CaptureResult.Fail(kind);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    // ignore temp cleanup failure
                }
            }
        }

        private async Task<FolderFallbackResult> FillFolderCovers(PluginOptions options, CancellationToken cancellationToken)
        {
            var success = 0;
            var failed = 0;
            var allItems = FetchScopedItems(options);
            var pending = allItems
                .Where(item => item.IsFolder && NeedsFolderCover(item, options))
                .OrderByDescending(item => PathDepth(item.Path))
                .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (pending.Count == 0)
            {
                _logger.Info("文件夹封面兜底：没有需要处理的文件夹。");
                return new FolderFallbackResult { Remaining = 0 };
            }

            _logger.Info($"文件夹封面兜底：待处理 {pending.Count} 个文件夹。");

            for (var pass = 1; pass <= 4 && pending.Count > 0; pass++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var changed = false;

                foreach (var folder in pending.ToList())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var candidate = FindFolderCoverCandidate(folder, allItems);
                    if (candidate == null) continue;

                    try
                    {
                        await SaveBorrowedFolderImage(folder, candidate, cancellationToken).ConfigureAwait(false);
                        success += 1;
                        changed = true;
                        _logger.Info($"文件夹封面已借用：{folder.Name} <- {candidate.Item.Name}（{candidate.Reason}）");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        failed += 1;
                        _logger.Warn($"文件夹封面借用失败：{folder.Name} <- {candidate.Item.Name}，{error.Message}");
                    }
                }

                allItems = FetchScopedItems(options);
                pending = allItems
                    .Where(item => item.IsFolder && NeedsFolderCover(item, options))
                    .OrderByDescending(item => PathDepth(item.Path))
                    .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                _logger.Info($"文件夹封面兜底第 {pass} 轮：成功 {success}，失败 {failed}，剩余 {pending.Count}");
                if (!changed) break;
            }

            if (pending.Count > 0)
            {
                foreach (var folder in pending.Take(20))
                {
                    _logger.Warn($"文件夹封面仍缺失：{folder.Name} {folder.Path}");
                }
            }

            return new FolderFallbackResult { Success = success, Failed = failed, Remaining = pending.Count };
        }

        private async Task<bool> TryFallbackVideoCover(BaseItem item, PluginOptions options,
            CaptureFailureKind failureKind, CancellationToken cancellationToken)
        {
            if (!options.FallbackVideoPrimary) return false;

            try
            {
                var workItem = _libraryManager.GetItemById(item.InternalId) ?? item;
                if (workItem.HasImage(ImageType.Primary)) return true;

                var allItems = FetchScopedItems(options);
                var candidate = FindVideoCoverCandidate(workItem, allItems);
                if (candidate == null)
                {
                    _logger.Warn($"视频封面兜底失败：{item.Name}，没有可借用封面。");
                    return false;
                }

                await SaveBorrowedImage(workItem, candidate, cancellationToken).ConfigureAwait(false);
                _logger.Info($"视频封面已借用：{item.Name} <- {candidate.Item.Name}（{candidate.Reason}，原失败 {failureKind}）");
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                _logger.Warn($"视频封面兜底失败：{item.Name}，{error.Message}");
                return false;
            }
        }

        private FolderCoverCandidate FindVideoCoverCandidate(BaseItem video, List<BaseItem> allItems)
        {
            var videoPath = NormalizePath(video.Path);
            if (string.IsNullOrWhiteSpace(videoPath)) return null;

            var parentPath = ParentPath(videoPath);
            var grandParentPath = ParentPath(parentPath);
            var candidates = new List<FolderCoverCandidate>();

            foreach (var item in allItems)
            {
                if (item.InternalId == video.InternalId) continue;
                if (string.IsNullOrWhiteSpace(item.Path)) continue;
                if (!TryGetUsablePrimaryImagePath(item, out var imagePath)) continue;

                var itemPath = NormalizePath(item.Path);
                var itemParentPath = ParentPath(itemPath);
                var isVideo = string.Equals(item.MediaType, MediaType.Video, StringComparison.OrdinalIgnoreCase);
                var isFolder = item.IsFolder;

                if (isVideo && PathsEqual(parentPath, itemParentPath))
                {
                    candidates.Add(new FolderCoverCandidate
                    {
                        Item = item,
                        ImagePath = imagePath,
                        Reason = "同文件夹视频",
                        Priority = 10,
                        Distance = 0
                    });
                    continue;
                }

                if (isFolder && PathsEqual(parentPath, itemPath))
                {
                    candidates.Add(new FolderCoverCandidate
                    {
                        Item = item,
                        ImagePath = imagePath,
                        Reason = "父文件夹",
                        Priority = 20,
                        Distance = 0
                    });
                    continue;
                }

                if (isVideo && IsDescendantPath(grandParentPath, itemPath))
                {
                    candidates.Add(new FolderCoverCandidate
                    {
                        Item = item,
                        ImagePath = imagePath,
                        Reason = "同系列视频",
                        Priority = 30,
                        Distance = Math.Abs(PathDepth(itemPath) - PathDepth(videoPath))
                    });
                    continue;
                }

                if (isFolder && IsDescendantPath(itemPath, videoPath))
                {
                    candidates.Add(new FolderCoverCandidate
                    {
                        Item = item,
                        ImagePath = imagePath,
                        Reason = "祖先文件夹",
                        Priority = 40,
                        Distance = PathDepth(videoPath) - PathDepth(itemPath)
                    });
                    continue;
                }

                if (isFolder && PathsEqual(ParentPath(itemPath), ParentPath(parentPath)))
                {
                    candidates.Add(new FolderCoverCandidate
                    {
                        Item = item,
                        ImagePath = imagePath,
                        Reason = "同级文件夹",
                        Priority = 50,
                        Distance = 0
                    });
                }
            }

            return candidates
                .OrderBy(candidate => candidate.Priority)
                .ThenBy(candidate => candidate.Distance)
                .ThenBy(candidate => candidate.Item.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        private bool NeedsFolderCover(BaseItem folder, PluginOptions options)
        {
            var keywords = SplitCsv(options.ExcludeKeywords);
            if (keywords.Any(keyword =>
                    (folder.Name?.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                    (folder.Path?.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0))
                return false;

            if (!folder.HasImage(ImageType.Primary)) return true;
            if (!options.RepairBrokenPrimary) return false;

            var image = folder.GetImageInfo(ImageType.Primary, 0);
            return image != null && !string.IsNullOrWhiteSpace(image.Path) && !_fileSystem.FileExists(image.Path);
        }

        private FolderCoverCandidate FindFolderCoverCandidate(BaseItem folder, List<BaseItem> allItems)
        {
            var folderPath = NormalizePath(folder.Path);
            if (string.IsNullOrWhiteSpace(folderPath)) return null;

            var parentPath = ParentPath(folderPath);
            var candidates = new List<FolderCoverCandidate>();

            foreach (var item in allItems)
            {
                if (item.InternalId == folder.InternalId) continue;
                if (string.IsNullOrWhiteSpace(item.Path)) continue;
                if (!TryGetUsablePrimaryImagePath(item, out var imagePath)) continue;

                var itemPath = NormalizePath(item.Path);
                var isVideo = string.Equals(item.MediaType, MediaType.Video, StringComparison.OrdinalIgnoreCase);
                var isFolder = item.IsFolder;

                if (isVideo && IsDescendantPath(folderPath, itemPath))
                {
                    candidates.Add(new FolderCoverCandidate
                    {
                        Item = item,
                        ImagePath = imagePath,
                        Reason = "子视频",
                        Priority = 10,
                        Distance = RelativeDepth(folderPath, itemPath)
                    });
                    continue;
                }

                if (isFolder && IsDescendantPath(folderPath, itemPath))
                {
                    candidates.Add(new FolderCoverCandidate
                    {
                        Item = item,
                        ImagePath = imagePath,
                        Reason = "子文件夹",
                        Priority = 20,
                        Distance = RelativeDepth(folderPath, itemPath)
                    });
                    continue;
                }

                var itemParentPath = ParentPath(itemPath);
                if (isVideo && PathsEqual(parentPath, itemParentPath))
                {
                    candidates.Add(new FolderCoverCandidate
                    {
                        Item = item,
                        ImagePath = imagePath,
                        Reason = "同级视频",
                        Priority = 30,
                        Distance = 0
                    });
                    continue;
                }

                if (isFolder && PathsEqual(parentPath, itemParentPath))
                {
                    candidates.Add(new FolderCoverCandidate
                    {
                        Item = item,
                        ImagePath = imagePath,
                        Reason = "同级文件夹",
                        Priority = 40,
                        Distance = 0
                    });
                    continue;
                }

                if (isFolder && IsDescendantPath(itemPath, folderPath))
                {
                    candidates.Add(new FolderCoverCandidate
                    {
                        Item = item,
                        ImagePath = imagePath,
                        Reason = "最近父级文件夹",
                        Priority = 50,
                        Distance = PathDepth(folderPath) - PathDepth(itemPath)
                    });
                }
            }

            return candidates
                .OrderBy(candidate => candidate.Priority)
                .ThenBy(candidate => candidate.Distance)
                .ThenBy(candidate => candidate.Item.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        private bool TryGetUsablePrimaryImagePath(BaseItem item, out string imagePath)
        {
            imagePath = null;
            if (!item.HasImage(ImageType.Primary)) return false;

            var image = item.GetImageInfo(ImageType.Primary, 0);
            if (image == null || string.IsNullOrWhiteSpace(image.Path)) return false;
            if (!_fileSystem.FileExists(image.Path)) return false;

            imagePath = image.Path;
            return true;
        }

        private async Task SaveBorrowedFolderImage(BaseItem folder, FolderCoverCandidate candidate,
            CancellationToken cancellationToken)
        {
            await SaveBorrowedImage(folder, candidate, cancellationToken).ConfigureAwait(false);
        }

        private async Task SaveBorrowedImage(BaseItem target, FolderCoverCandidate candidate,
            CancellationToken cancellationToken)
        {
            var workItem = _libraryManager.GetItemById(target.InternalId) ?? target;
            var libraryOptions = _libraryManager.GetLibraryOptions(workItem);
            var directoryService = new DirectoryService(_logger, _fileSystem);
            await _providerManager.SaveImage(workItem, libraryOptions, candidate.ImagePath, ImageType.Primary,
                    null, new[] { candidate.Item.InternalId }, directoryService, true, cancellationToken)
                .ConfigureAwait(false);
            _libraryManager.UpdateImages(workItem);
            workItem.UpdateToRepository(ItemUpdateType.ImageUpdate);
        }

        private string ResolveInput(BaseItem item)
        {
            if (string.Equals(Path.GetExtension(item.Path), ".strm", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    return File.ReadLines(item.Path).Select(line => line.Trim())
                        .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith("#", StringComparison.Ordinal));
                }
                catch (Exception error)
                {
                    _logger.Warn($"读取 STRM 失败：{item.Path} - {error.Message}");
                    return null;
                }
            }

            return item.Path;
        }

        private static TimeSpan SeekFor(BaseItem item, int percent)
        {
            var ticks = item.RunTimeTicks ?? 0;
            if (ticks <= 0) return TimeSpan.FromSeconds(10);
            var total = TimeSpan.FromTicks(ticks);
            var seconds = Math.Max(5, total.TotalSeconds * percent / 100.0);
            seconds = Math.Min(seconds, Math.Max(5, total.TotalSeconds - 5));
            return TimeSpan.FromSeconds(seconds);
        }

        private async Task<FfmpegResult> RunFfmpeg(string ffmpegPath, string source, TimeSpan seek, string outputPath,
            CancellationToken cancellationToken)
        {
            var executable = string.IsNullOrWhiteSpace(ffmpegPath) ? "/bin/ffmpeg" : ffmpegPath;
            var args = BuildFfmpegArgs(source, seek, outputPath);
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };

            using (var process = Process.Start(startInfo))
            {
                var stderrTask = process.StandardError.ReadToEndAsync();
                var timeoutTask = Task.Delay(TimeSpan.FromSeconds(120), cancellationToken);
                var exitTask = Task.Run(() =>
                {
                    process.WaitForExit();
                    return process.ExitCode;
                }, cancellationToken);

                var winner = await Task.WhenAny(exitTask, timeoutTask).ConfigureAwait(false);
                if (winner == timeoutTask)
                {
                    TryKill(process);
                    return FfmpegResult.Fail("ffmpeg 超时", CaptureFailureKind.Timeout);
                }

                var stderr = await stderrTask.ConfigureAwait(false);
                if (exitTask.Result == 0) return FfmpegResult.Ok();
                return FfmpegResult.Fail(stderr, Classify(stderr));
            }
        }

        private static string BuildFfmpegArgs(string source, TimeSpan seek, string outputPath)
        {
            var seekText = seek.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);
            var headers = "";
            if (source.IndexOf("115play.embys.cc", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                headers = "-user_agent \"Mozilla/5.0\" -headers \"Referer: https://115play.embys.cc/\\r\\n\" ";
            }

            return $"-hide_banner -loglevel error -y {headers}-ss {Quote(seekText)} -i {Quote(source)} " +
                   "-frames:v 1 -vf \"scale='min(1280,iw)':-2\" -q:v 3 " + Quote(outputPath);
        }

        private static bool IsValidJpeg(string path)
        {
            if (!File.Exists(path)) return false;
            var info = new FileInfo(path);
            return info.Length > 4096;
        }

        private static IEnumerable<int> ParsePositions(string value)
        {
            var parsed = SplitCsv(value)
                .Select(part => int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0)
                .Where(n => n >= 1 && n <= 95)
                .Distinct()
                .ToList();

            return parsed.Count == 0 ? new[] { 10, 30, 50, 70 } : parsed;
        }

        private static IEnumerable<string> SplitCsv(string value)
        {
            return (value ?? "")
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim())
                .Where(part => !string.IsNullOrWhiteSpace(part));
        }

        private static CaptureFailureKind Classify(string message)
        {
            var text = message ?? "";
            if (text.IndexOf("403", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("429", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("too many", StringComparison.OrdinalIgnoreCase) >= 0)
                return CaptureFailureKind.Blocked;

            if (text.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0)
                return CaptureFailureKind.Timeout;

            return CaptureFailureKind.Normal;
        }

        private static string Quote(string value)
        {
            return "\"" + (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        private static string NormalizePath(string path)
        {
            return (path ?? "").Trim().TrimEnd('/', '\\');
        }

        private static string ParentPath(string path)
        {
            var normalized = NormalizePath(path);
            var index = normalized.LastIndexOfAny(new[] { '/', '\\' });
            return index <= 0 ? "" : normalized.Substring(0, index);
        }

        private static bool PathsEqual(string left, string right)
        {
            return string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsDescendantPath(string parentPath, string childPath)
        {
            var parent = NormalizePath(parentPath);
            var child = NormalizePath(childPath);
            if (string.IsNullOrWhiteSpace(parent) || string.IsNullOrWhiteSpace(child)) return false;
            return child.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase) ||
                   child.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static int PathDepth(string path)
        {
            return NormalizePath(path).Count(ch => ch == '/' || ch == '\\');
        }

        private static int RelativeDepth(string parentPath, string childPath)
        {
            var parent = NormalizePath(parentPath);
            var child = NormalizePath(childPath);
            if (string.IsNullOrWhiteSpace(parent) || !IsDescendantPath(parent, child)) return int.MaxValue;

            var relative = child.Substring(parent.Length).TrimStart('/', '\\');
            return string.IsNullOrWhiteSpace(relative)
                ? 0
                : relative.Count(ch => ch == '/' || ch == '\\') + 1;
        }

        private static void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch
            {
                // ignored
            }
        }

        private sealed class FolderCoverCandidate
        {
            public BaseItem Item { get; set; }
            public string ImagePath { get; set; }
            public string Reason { get; set; }
            public int Priority { get; set; }
            public int Distance { get; set; }
        }

        private sealed class FolderFallbackResult
        {
            public int Success { get; set; }
            public int Failed { get; set; }
            public int Remaining { get; set; }
        }

        private sealed class FfmpegResult
        {
            public bool Success { get; private set; }
            public string Error { get; private set; }
            public CaptureFailureKind FailureKind { get; private set; }

            public static FfmpegResult Ok()
            {
                return new FfmpegResult { Success = true };
            }

            public static FfmpegResult Fail(string error, CaptureFailureKind kind)
            {
                return new FfmpegResult { Success = false, Error = error ?? "", FailureKind = kind };
            }
        }

        private sealed class CaptureResult
        {
            public bool Success { get; private set; }
            public bool Skipped { get; private set; }
            public CaptureFailureKind FailureKind { get; private set; }

            public static CaptureResult Ok(CaptureFailureKind kind = CaptureFailureKind.Normal)
            {
                return new CaptureResult { Success = true, FailureKind = kind };
            }

            public static CaptureResult Skip()
            {
                return new CaptureResult { Skipped = true };
            }

            public static CaptureResult Fail(CaptureFailureKind kind)
            {
                return new CaptureResult { FailureKind = kind };
            }
        }
    }
}
