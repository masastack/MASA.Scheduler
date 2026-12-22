// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Scheduler.Services.Worker.Domain.Managers.Workers.Resources;

/// <summary>
/// 定时清理 Worker 磁盘上长时间未使用的 JobApp 资源目录，防止 ExtractFiles / ResourceFiles 无限增长。
/// <para>
/// 可通过配置调整（均为可选）：
/// <c>JobAppResource:RetentionHours</c>（默认 72，解压目录自上次使用起保留多久）、
/// <c>JobAppResource:CleanupIntervalMinutes</c>（默认 60，清理间隔）。
/// </para>
/// </summary>
public sealed class JobAppResourceCleanupService : BackgroundService
{
    private const int DEFAULT_RETENTION_HOURS = 72;
    private const int DEFAULT_INTERVAL_MINUTES = 60;
    // 启动后稍等再清理，避免和任务队列初始化抢资源；升级前遗留的旧目录会在第一轮被回收
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);
    // 发布临时目录/下载临时目录的宽限期：正常几秒内就会结束，超过则认为是进程异常退出的残留
    private static readonly TimeSpan StagingGrace = TimeSpan.FromHours(1);

    private readonly JobAppResourceStore _store;
    private readonly ILogger<JobAppResourceCleanupService> _logger;
    private readonly TimeSpan _retention;
    private readonly TimeSpan _interval;

    public JobAppResourceCleanupService(
        JobAppResourceStore store,
        IConfiguration configuration,
        ILogger<JobAppResourceCleanupService> logger)
    {
        _store = store;
        _logger = logger;

        var retentionHours = configuration.GetValue("JobAppResource:RetentionHours", DEFAULT_RETENTION_HOURS);
        var intervalMinutes = configuration.GetValue("JobAppResource:CleanupIntervalMinutes", DEFAULT_INTERVAL_MINUTES);

        _retention = TimeSpan.FromHours(retentionHours > 0 ? retentionHours : DEFAULT_RETENTION_HOURS);
        _interval = TimeSpan.FromMinutes(intervalMinutes > 0 ? intervalMinutes : DEFAULT_INTERVAL_MINUTES);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                RunOnce();

                await Task.Delay(_interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // 应用停止
        }
    }

    private void RunOnce()
    {
        try
        {
            var result = _store.Cleanup(_retention, StagingGrace);

            _logger.LogInformation(
                "JobApp resource cleanup finished. Removed {Count} directories, reclaimed {SizeMb:N1} MB (retention {RetentionHours}h)",
                result.RemovedDirectories,
                result.ReclaimedBytes / 1024d / 1024d,
                _retention.TotalHours);
        }
        catch (Exception ex)
        {
            // 清理失败不能影响任务调度，下一轮再试
            _logger.LogError(ex, "JobApp resource cleanup failed");
        }
    }
}
