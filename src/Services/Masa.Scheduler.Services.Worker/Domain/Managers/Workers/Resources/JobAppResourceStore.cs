// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Scheduler.Services.Worker.Domain.Managers.Workers.Resources;

/// <summary>
/// Worker 本地的 JobApp 资源缓存。
/// <para>
/// 同一个资源版本（JobAppIdentity + Version + 文件来源）在一个 Worker 上只保留一份解压目录，所有引用它的 Job 共享，
/// 而不是每个 Job 各存一份压缩包和一份解压目录（正式环境 99 个 Job 共用同一个包时会放大约 99 倍）。
/// </para>
/// <para>
/// 目录布局：<c>{root}/ExtractFiles/{JobAppIdentity}/{Version}-{来源指纹}</c>。
/// 下载的压缩包只在发布前的临时目录（<c>{root}/ResourceFiles/...</c>）里存在，解压成功后立即删除。
/// </para>
/// </summary>
public sealed class JobAppResourceStore
{
    internal const string STAGING_PREFIX = ".staging-";
    internal const string DELETING_PREFIX = ".deleting-";

    private readonly ILogger<JobAppResourceStore> _logger;
    private readonly object _syncRoot = new();
    // 正在被任务（或发布流程）使用的目录 -> 引用计数；清理任务不会删除这些目录
    private readonly Dictionary<string, int> _inUse = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public string ResourceRoot { get; }

    public string ExtractRoot { get; }

    public JobAppResourceStore(ILogger<JobAppResourceStore> logger) : this(Environment.CurrentDirectory, logger)
    {
    }

    internal JobAppResourceStore(string rootPath, ILogger<JobAppResourceStore> logger)
    {
        _logger = logger;
        ResourceRoot = Path.Combine(rootPath, "ResourceFiles");
        ExtractRoot = Path.Combine(rootPath, "ExtractFiles");
    }

    /// <summary>
    /// 确保资源已在本机就绪并返回租约。租约存在期间，该目录不会被清理任务删除；任务结束后请释放租约。
    /// </summary>
    /// <param name="resource">资源信息</param>
    /// <param name="materializeAsync">
    /// 首次使用时调用：参数依次为「下载临时目录」与「解压临时目录」。
    /// 回调只需把资源下载到第一个目录，并把可运行的内容放进第二个目录；发布（原子改名）由本类完成。
    /// </param>
    public async Task<JobAppResourceLease> AcquireAsync(
        SchedulerResourceDto resource,
        Func<string, string, Task> materializeAsync,
        CancellationToken token = default)
    {
        var extractPath = GetExtractPath(resource);

        // 先登记再检查目录是否存在，避免清理任务在「检查」和「使用」之间把目录删掉
        var lease = Lease(extractPath);
        try
        {
            if (!Directory.Exists(extractPath))
            {
                var gate = _gates.GetOrAdd(extractPath, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(token);
                try
                {
                    // 同一资源并发首次使用时，只有一个任务真正下载解压，其余等待后直接复用
                    if (!Directory.Exists(extractPath))
                    {
                        await PublishAsync(resource, extractPath, materializeAsync);
                    }
                }
                finally
                {
                    gate.Release();
                }
            }

            Touch(extractPath);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal string GetExtractPath(SchedulerResourceDto resource)
    {
        var identity = SanitizeSegment(resource.JobAppIdentity);
        var version = SanitizeSegment(resource.Version);
        // 资源的名称或下载地址被修改后指纹随之变化，会得到一个新目录，不会复用旧内容
        return Path.Combine(ExtractRoot, identity, $"{version}-{Fingerprint(resource)}");
    }

    private async Task PublishAsync(SchedulerResourceDto resource, string extractPath, Func<string, string, Task> materializeAsync)
    {
        var identity = SanitizeSegment(resource.JobAppIdentity);
        var name = Path.GetFileName(extractPath);
        var suffix = Guid.NewGuid().ToString("N");

        // 临时解压目录必须与最终目录在同一父目录下，才能保证改名是原子操作
        var stagingExtractPath = Path.Combine(Path.GetDirectoryName(extractPath)!, $"{STAGING_PREFIX}{name}-{suffix}");
        var downloadPath = Path.Combine(ResourceRoot, identity, $"{name}-{suffix}");

        using var stagingLease = Lease(stagingExtractPath);
        using var downloadLease = Lease(downloadPath);

        try
        {
            Directory.CreateDirectory(stagingExtractPath);
            Directory.CreateDirectory(downloadPath);

            await materializeAsync(downloadPath, stagingExtractPath);

            try
            {
                // 目录一旦以最终名字出现就一定是完整的，不会被别的任务读到解压到一半的内容
                Directory.Move(stagingExtractPath, extractPath);
            }
            catch (IOException) when (Directory.Exists(extractPath))
            {
                // 多个进程共用同一块磁盘时，别人先发布完成了，直接用别人的
                _logger.LogDebug("Resource already published by another process: {ExtractPath}", extractPath);
            }
        }
        finally
        {
            // 失败或已发布后，临时目录与下载的压缩包都不再需要
            TryDeleteDirectory(stagingExtractPath);
            TryDeleteDirectory(downloadPath);
        }
    }

    /// <summary>
    /// 清理长时间未使用的目录（包含升级前按 jobId 存放的旧目录），正在使用的目录一律跳过。
    /// </summary>
    /// <param name="retention">解压目录自上次使用起的保留时长</param>
    /// <param name="stagingGrace">下载临时目录/发布临时目录的宽限时长（用于回收进程异常退出的残留）</param>
    public JobAppResourceCleanupResult Cleanup(TimeSpan retention, TimeSpan stagingGrace)
    {
        var result = new JobAppResourceCleanupResult();
        var now = DateTime.UtcNow;

        // ResourceFiles 里只可能是发布前的下载临时目录（或升级前遗留的压缩包），不再有任何读取方
        CleanupRoot(ResourceRoot, _ => stagingGrace, now, result);
        CleanupRoot(
            ExtractRoot,
            dirName => dirName.StartsWith(STAGING_PREFIX, StringComparison.Ordinal) ? stagingGrace : retention,
            now,
            result);

        return result;
    }

    private void CleanupRoot(string root, Func<string, TimeSpan> getThreshold, DateTime now, JobAppResourceCleanupResult result)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var groupPath in EnumerateDirectoriesSafe(root))
        {
            foreach (var dirPath in EnumerateDirectoriesSafe(groupPath))
            {
                var dirName = Path.GetFileName(dirPath);

                try
                {
                    if (dirName.StartsWith(DELETING_PREFIX, StringComparison.Ordinal))
                    {
                        // 上次删除到一半进程退出留下的
                        result.Add(GetDirectorySize(dirPath), TryDeleteDirectory(dirPath));
                        continue;
                    }

                    var lastUsed = Directory.GetLastWriteTimeUtc(dirPath);
                    if (now - lastUsed < getThreshold(dirName))
                    {
                        continue;
                    }

                    var size = GetDirectorySize(dirPath);
                    result.Add(size, TryRemove(dirPath));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Cleanup resource directory failed: {Path}", dirPath);
                }
            }

            // 只回收升级前按 jobId（Guid）命名的空目录；按资源标识命名的目录可能正在被并发创建，不动
            if (Guid.TryParse(Path.GetFileName(groupPath), out _))
            {
                TryDeleteEmptyDirectory(groupPath);
            }
        }
    }

    /// <summary>
    /// 在没有任何使用者的前提下删除目录：先在锁内改名（与登记使用者互斥），再在锁外慢慢删，
    /// 这样任务拿到租约后目录要么完整存在、要么已不存在（会重新下载），不会读到删除一半的内容。
    /// </summary>
    internal bool TryRemove(string path)
    {
        string trashPath;

        lock (_syncRoot)
        {
            if (_inUse.ContainsKey(path))
            {
                return false;
            }

            trashPath = Path.Combine(
                Path.GetDirectoryName(path)!,
                $"{DELETING_PREFIX}{Path.GetFileName(path)}-{Guid.NewGuid():N}");

            try
            {
                Directory.Move(path, trashPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Rename resource directory before delete failed: {Path}", path);
                return false;
            }
        }

        _gates.TryRemove(path, out _);

        if (!TryDeleteDirectory(trashPath))
        {
            // 留给下一轮清理（.deleting- 前缀的目录会被无条件删除）
            _logger.LogWarning("Delete resource directory failed, will retry next time: {Path}", trashPath);
        }

        return true;
    }

    private JobAppResourceLease Lease(string path)
    {
        lock (_syncRoot)
        {
            _inUse[path] = _inUse.TryGetValue(path, out var count) ? count + 1 : 1;
        }

        return new JobAppResourceLease(path, Release);
    }

    private void Release(string path)
    {
        lock (_syncRoot)
        {
            if (_inUse.TryGetValue(path, out var count))
            {
                if (count <= 1)
                {
                    _inUse.Remove(path);
                }
                else
                {
                    _inUse[path] = count - 1;
                }
            }
        }

        // 任务结束也刷新一次，让「最后使用时间」不早于任务结束时间
        Touch(path);
    }

    private static void Touch(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
        }
        catch
        {
            // 只是用于判断是否闲置，失败不影响任务运行
        }
    }

    private static IEnumerable<string> EnumerateDirectoriesSafe(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    private static long GetDirectorySize(string path)
    {
        try
        {
            return new DirectoryInfo(path)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(file =>
                {
                    try
                    {
                        return file.Length;
                    }
                    catch
                    {
                        return 0L;
                    }
                });
        }
        catch
        {
            return 0L;
        }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path, false);
            }
        }
        catch
        {
            // 非空或被并发使用，忽略
        }
    }

    private static string Fingerprint(SchedulerResourceDto resource)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{resource.Name}\n{resource.FilePath}"));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }

    /// <summary>
    /// 资源标识与版本号由用户在界面上录入，落盘前去掉路径分隔符等非法字符，避免写到缓存目录之外。
    /// </summary>
    internal static string SanitizeSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "_";
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(value.Length);

        foreach (var c in value.Trim())
        {
            builder.Append(c == '\\' || Array.IndexOf(invalidChars, c) >= 0 ? '_' : c);
        }

        // 去掉前导的点，防止出现 ".." 以及与内部的 .staging-/.deleting- 前缀冲突
        var segment = builder.ToString().TrimStart('.');

        return segment.Length == 0 ? "_" : segment;
    }
}

/// <summary>
/// 资源目录的使用凭证。持有期间目录不会被清理；释放后即可被清理任务回收。
/// </summary>
public sealed class JobAppResourceLease : IDisposable
{
    private readonly Action<string> _release;
    private int _disposed;

    internal JobAppResourceLease(string extractPath, Action<string> release)
    {
        ExtractPath = extractPath;
        _release = release;
    }

    /// <summary>
    /// 已就绪、可直接运行的资源解压目录
    /// </summary>
    public string ExtractPath { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _release(ExtractPath);
        }
    }
}

public sealed class JobAppResourceCleanupResult
{
    public int RemovedDirectories { get; private set; }

    public long ReclaimedBytes { get; private set; }

    internal void Add(long bytes, bool removed)
    {
        if (!removed)
        {
            return;
        }

        RemovedDirectories++;
        ReclaimedBytes += bytes;
    }
}
