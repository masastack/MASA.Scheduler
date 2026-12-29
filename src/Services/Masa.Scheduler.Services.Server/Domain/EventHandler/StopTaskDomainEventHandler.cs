// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Scheduler.Services.Server.Domain.EventHandler;

public class StopTaskDomainEventHandler
{
    private readonly ISchedulerTaskRepository _schedulerTaskRepository;
    private readonly ISchedulerJobRepository _schedulerJobRepository;
    private readonly SchedulerServerManager _serverManager;
    private readonly SignalRUtils _signalRUtils;
    private readonly IMapper _mapper;
    private readonly IDistributedCacheClient _distributedCacheClient;
    private readonly IIntegrationEventBus _eventBus;
    private readonly ISchedulerBackend _schedulerBackend;

    public StopTaskDomainEventHandler(
        ISchedulerTaskRepository schedulerTaskRepository,
        IIntegrationEventBus eventBus,
        SchedulerServerManager serverManager,
        ISchedulerJobRepository schedulerJobRepository,
        SignalRUtils signalRUtils,
        IMapper mapper,
        IDistributedCacheClient distributedCacheClient,
        ISchedulerBackend schedulerBackend)
    {
        _schedulerTaskRepository = schedulerTaskRepository;
        _eventBus = eventBus;
        _serverManager = serverManager;
        _schedulerJobRepository = schedulerJobRepository;
        _signalRUtils = signalRUtils;
        _mapper = mapper;
        _distributedCacheClient = distributedCacheClient;
        _schedulerBackend = schedulerBackend;
    }

    [EventHandler(1)]
    public async Task StopTaskAsync(StopTaskDomainEvent @event)
    {
        var task = await _schedulerTaskRepository.FindAsync(t => t.Id == @event.Request.TaskId);

        if (task == null)
        {
            throw new UserFriendlyException($"Scheduler Task not found, Id: {@event.Request.TaskId}");
        }

        if (task.TaskStatus != TaskRunStatus.Running && task.TaskStatus != TaskRunStatus.WaitToRun && task.TaskStatus != TaskRunStatus.WaitToRetry && task.TaskStatus != TaskRunStatus.Timeout)
        {
            throw new UserFriendlyException("Only Process status can be stop");
        }

        if (task.TaskStatus == TaskRunStatus.Running || task.TaskStatus == TaskRunStatus.Timeout)
        {
            await _serverManager.StopTask(task.Id, task.WorkerHost);
        }

        if (!@event.IsRestart)
        {
            if (task.TaskStatus == TaskRunStatus.WaitToRetry)
            {
                await _schedulerBackend.RemoveDelayTask(task.Id, task.JobId);
            }

            task.TaskEnd(TaskRunStatus.Failure, $"User manual stop task, OperatorId: {@event.Request.OperatorId}");

            await _schedulerTaskRepository.UpdateAsync(task);

            var job = await _schedulerJobRepository.FindAsync(j => j.Id == task.JobId);

            if (job != null)
            {
                job.UpdateLastRunDetail(TaskRunStatus.Failure);
                await _schedulerJobRepository.UpdateAsync(job);
            }

            await _schedulerTaskRepository.UnitOfWork.SaveChangesAsync();
            await _schedulerTaskRepository.UnitOfWork.CommitAsync();

            var dto = _mapper.Map<SchedulerTaskDto>(task);

            var waitForRunTaskId = job == null ? null : await _schedulerTaskRepository.FindNextWaitingTaskIdAsync(task.JobId);

            if (waitForRunTaskId.HasValue)
            {
                var startWaittingTaskevent = new StartWaitingTaskIntergrationEvent()
                {
                    TaskId = waitForRunTaskId.Value,
                    OperatorId = task.OperatorId,
                };

                await _eventBus.PublishAsync(startWaittingTaskevent);
            }

            _distributedCacheClient.Remove($"{CacheKeys.TASK_RETRY_COUNT}_{task.Id}");

            await _signalRUtils.SendNoticationByGroup(ConstStrings.GLOBAL_GROUP, SignalRMethodConsts.GET_NOTIFICATION, dto);
        }
    }
}
