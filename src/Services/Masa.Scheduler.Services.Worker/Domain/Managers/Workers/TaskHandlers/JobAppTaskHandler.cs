// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Scheduler.Services.Worker.Domain.Managers.Workers.TaskHandlers;

public class JobAppTaskHandler : ITaskHandler
{
    const string JOB_SHELL_SOURCE_PATH = "/JobShell";
    const string JOB_SHELL_NAME = "Masa.Scheduler.Shells.JobShell.dll";
    const string DLL_EXTENSION = ".dll";
    const string ZIP_EXTENSION = ".zip";

    private string _rootPath = Environment.CurrentDirectory;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<JobAppTaskHandler> _logger;
    private readonly SchedulerLogger _schedulerLogger;
    private readonly IMasaStackConfig _masaStackConfig;
    private readonly IMultiEnvironmentContext _multiEnvironmentContext;
    private readonly JobAppResourceStore _resourceStore;
    private Guid _taskId;
    private Guid _jobId;
    private string _message = string.Empty;

    public JobAppTaskHandler(
        IHttpClientFactory httpClientFactory,
        ILogger<JobAppTaskHandler> logger,
        ILoggerFactory loggerFactory,
        SchedulerLogger schedulerLogger,
        IMasaStackConfig masaStackConfig,
        IMultiEnvironmentContext multiEnvironmentContext,
        JobAppResourceStore resourceStore)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _schedulerLogger = schedulerLogger;
        _masaStackConfig = masaStackConfig;
        _multiEnvironmentContext = multiEnvironmentContext;
        _resourceStore = resourceStore;
    }

    TaskRunStatus _runStatus = TaskRunStatus.Failure;

    public async Task<TaskRunStatus> RunTask(Guid taskId, SchedulerJobDto jobDto, DateTimeOffset excuteTime, string? traceId, string? spanId, CancellationToken token)
    {
        _taskId = taskId;
        _jobId = jobDto.Id;

        if (jobDto.JobAppConfig is null)
        {
            throw new UserFriendlyException("JobAppConfig is required in JobApp Task");
        }

        if (jobDto.JobAppConfig.SchedulerResourceDto is null)
        {
            throw new UserFriendlyException("Scheduler Resource cannot be null");
        }

        var resource = jobDto.JobAppConfig.SchedulerResourceDto;

        if (string.IsNullOrEmpty(resource.FilePath))
        {
            throw new UserFriendlyException("Scheduler Resource FilePath cannot empty");
        }

        _runStatus = TaskRunStatus.Failure;

        // 同一资源版本在本 Worker 上只保留一份，所有 Job 共享；持有租约期间（含整个运行过程）清理任务不会删除该目录
        using var resourceLease = await _resourceStore.AcquireAsync(
            resource,
            (downloadPath, extractPath) => PrepareResourceAsync(resource, downloadPath, extractPath),
            token);
        var jobExtractPath = resourceLease.ExtractPath;

        var processUtils = new ProcessUtils(_loggerFactory);

        processUtils.OutputDataReceived += JobAppOutputDataReceived;
        processUtils.ErrorDataReceived += JobAppErrorDataReceived;
        processUtils.Exit += JobApp_Exit;

        try
        {
            _schedulerLogger.LogInformation($"Process start", WriterTypes.Worker, taskId, jobDto.Id);
            var process = processUtils.Run("dotnet", GetJobShellRunParameter(jobDto, jobExtractPath, taskId, excuteTime, traceId, spanId));

            token.Register(() =>
            {
                if (!process.HasExited)
                {
                    _schedulerLogger.LogInformation($"Process kill", WriterTypes.Worker, taskId, jobDto.Id);
                    _runStatus = TaskRunStatus.Failure;
                    process.Kill();
                }
            });

            await process.WaitForExitAsync(token);
        }
        catch (Exception ex)
        {
            _schedulerLogger.LogError(ex, "Process run Error", WriterTypes.Worker, taskId, jobDto.Id);
            throw;
        }

        if (_runStatus == TaskRunStatus.Failure && !string.IsNullOrEmpty(_message))
        {
            throw new UserFriendlyException(_message);
        }

        return _runStatus;
    }

    private void JobApp_Exit(object? sender, EventArgs e)
    {
        _schedulerLogger.LogInformation("Job Exits", WriterTypes.Worker, _taskId, _jobId);
    }

    private string GetJobShellRunParameter(SchedulerJobDto dto, string jobExtractPath, Guid taskId, DateTimeOffset excuteTime, string? traceId = default, string? spanId = default)
    {
        var schedulerEnvironment = _multiEnvironmentContext.CurrentEnvironment;
        _schedulerLogger.LogInformation(
            $"[EnvTrace][Worker] _multiEnvironmentContext.CurrentEnvironment: {schedulerEnvironment ?? "<null>"}",
            WriterTypes.Worker,
            _taskId,
            _jobId);

        if (string.IsNullOrWhiteSpace(schedulerEnvironment))
        {
            throw new UserFriendlyException("CurrentEnvironment cannot be null or empty");
        }

        var parameters = new Shells.JobShell.Shared.ShellCommandModel(_rootPath + Path.Combine(JOB_SHELL_SOURCE_PATH, JOB_SHELL_NAME),
            taskId,
            Path.Combine(jobExtractPath, dto.JobAppConfig.JobEntryAssembly),
            dto.JobAppConfig.JobEntryClassName,
            traceId,
            spanId,
            excuteTime.Ticks,
            excuteTime.Offset.Ticks,
            dto.Id,
            _masaStackConfig.OtlpUrl,
            dto.JobAppConfig.JobParams,
            schedulerEnvironment
            ).ToString();
        _schedulerLogger.LogInformation(
            $"[EnvTrace][Worker] schedulerEnvironment passed to JobShell: {schedulerEnvironment}",
            WriterTypes.Worker,
            _taskId,
            _jobId);
        _schedulerLogger.LogInformation($"JobShell run parameter: {parameters}", WriterTypes.Worker, _taskId, _jobId);

        return parameters;
    }

    private void JobAppErrorDataReceived(object? sender, System.Diagnostics.DataReceivedEventArgs e)
    {
        if (e.Data == null)
        {
            return;
        }

        _schedulerLogger.LogError(e.Data, WriterTypes.Worker, _taskId, _jobId);

        _runStatus = TaskRunStatus.Failure;
    }

    private void JobAppOutputDataReceived(object? sender, System.Diagnostics.DataReceivedEventArgs e)
    {
        if (e.Data == null)
        {
            return;
        }

        var output = e.Data;

        if (output.StartsWith("{") && output.EndsWith("}"))
        {
            if (output.Contains("EventId"))
            {
                return;
            }

            JobShellRunResult? result = null;

            try
            {
                result = JsonSerializer.Deserialize<JobShellRunResult>(output);
            }
            catch (Exception ex)
            {
                _schedulerLogger.LogError(ex, $"JobShell Result Deserialize Error, output: {output}, exception message: {ex.Message}", WriterTypes.Worker, _taskId, _jobId);
                return;
            }

            if (result != null)
            {
                if (result.IsSuccess)
                {
                    _runStatus = TaskRunStatus.Success;
                }
                else
                {
                    _message = result.Message;
                }
            }
            else
            {
                _runStatus = TaskRunStatus.Failure;
            }
        }
        else
        {
            _schedulerLogger.LogInformation(output, WriterTypes.Job, _taskId, _jobId);
        }
    }

    /// <summary>
    /// 本机首次使用该资源版本时调用：下载到 <paramref name="downloadPath"/>，再把可运行的内容放到 <paramref name="extractPath"/>。
    /// 两个都是临时目录，成功后由 <see cref="JobAppResourceStore"/> 原子发布，下载的压缩包随即删除。
    /// </summary>
    private async Task PrepareResourceAsync(SchedulerResourceDto resource, string downloadPath, string extractPath)
    {
        var filePath = Path.Combine(downloadPath, resource.Name);

        _schedulerLogger.LogInformation($"Start download Resource", WriterTypes.Worker, _taskId, _jobId);
        await DownloadResource(resource, downloadPath);
        _schedulerLogger.LogInformation($"Download resource success", WriterTypes.Worker, _taskId, _jobId);

        if (!File.Exists(filePath))
        {
            throw new UserFriendlyException("Resource Files not exists");
        }

        if (resource.Name.EndsWith(DLL_EXTENSION))
        {
            _schedulerLogger.LogInformation($"Start copy resource. version: {resource.Version}", WriterTypes.Worker, _taskId, _jobId);
            await CopyFolder(downloadPath, extractPath);
            _schedulerLogger.LogInformation($"Copy resource success. version: {resource.Version}", WriterTypes.Worker, _taskId, _jobId);
        }
        else
        {
            _schedulerLogger.LogInformation($"Start decompress files. version: {resource.Version}", WriterTypes.Worker, _taskId, _jobId);
            DeCompressFile(resource, downloadPath, extractPath);
            _schedulerLogger.LogInformation($"Decompress files success. version: {resource.Version}", WriterTypes.Worker, _taskId, _jobId);
        }
    }

    private Task CopyFolder(string sources, string dest)
    {
        DirectoryInfo dinfo = new DirectoryInfo(sources);
        foreach (var f in dinfo.GetFileSystemInfos())
        {
            string destName = Path.Combine(dest, f.Name);
            if (f is FileInfo)
            {
                File.Copy(f.FullName, destName, true);
            }
            else
            {
                if (!Directory.Exists(destName))
                {
                    Directory.CreateDirectory(destName);
                }

                CopyFolder(f.FullName, destName);
            }
        }

        return Task.CompletedTask;
    }

    private async Task DownloadResource(SchedulerResourceDto resource, string resourcePath)
    {
        try
        {
            var path = resourcePath;

            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }

            var filePath = Path.Combine(path, resource.Name);

            var client = _httpClientFactory.CreateClient();

            var response = await client.GetAsync(resource.FilePath);

            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync();

            await using var fs = File.Create(filePath);

            stream.Seek(0, SeekOrigin.Begin);

            stream.CopyTo(fs);
        }
        catch (Exception ex)
        {
            _schedulerLogger.LogError(ex, "Download resource error", WriterTypes.Worker, _taskId, _jobId);
            throw;
        }
    }

    private void DeCompressFile(SchedulerResourceDto resource, string resourcePath, string jobExtractPath)
    {
        if (!resource.Name.EndsWith(ZIP_EXTENSION))
        {
            throw new UserFriendlyException("only support zip files");
        }

        var zipFilePath = Path.Combine(resourcePath, resource.Name);

        if (!File.Exists(zipFilePath))
        {
            throw new UserFriendlyException("cannot find zip files");
        }

        try
        {
            ZipFile.ExtractToDirectory(zipFilePath, jobExtractPath, true);
        }
        catch (Exception ex)
        {
            _schedulerLogger.LogError(ex, "Extract resource error", WriterTypes.Worker, _taskId, _jobId);
            throw;
        }
    }
}
