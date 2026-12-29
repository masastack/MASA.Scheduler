// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Scheduler.EntityFrameworkCore.Repositories;

public class SchedulerTaskRepository : Repository<SchedulerDbContext, SchedulerTask, Guid>, ISchedulerTaskRepository
{
    public SchedulerTaskRepository(SchedulerDbContext context, IUnitOfWork unitOfWork)
        : base(context, unitOfWork)
    {

    }

    public IQueryable<SchedulerTask> AsQueryable()
    {
        return Context.Set<SchedulerTask>().AsQueryable();
    }

    public async Task<bool> AnyAsync(Expression<Func<SchedulerTask, bool>> predicate)
    {
        return await Context.Set<SchedulerTask>().AnyAsync(predicate);
    }

    public async Task<Guid?> FindNextWaitingTaskIdAsync(Guid jobId)
    {
        // Keep TaskRunStatus.WaitToRun inline so EF emits a constant that matches the partial index
        // IX_SchedulerTask_WaitToRun_JobId_Time. Sorting by Id or CreationTime first lets PostgreSQL
        // walk a single-column index over the whole table.
        return await Context.Set<SchedulerTask>()
            .Where(t => t.JobId == jobId && t.TaskStatus == TaskRunStatus.WaitToRun)
            .OrderBy(t => t.SchedulerTime)
            .ThenBy(t => t.CreationTime)
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync();
    }
}
