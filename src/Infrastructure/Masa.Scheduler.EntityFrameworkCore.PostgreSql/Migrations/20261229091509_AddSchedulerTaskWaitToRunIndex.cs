using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Masa.Scheduler.Services.Server.Migrations
{
    public partial class AddSchedulerTaskWaitToRunIndex : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_SchedulerTask_WaitToRun_JobId_Time",
                schema: "server",
                table: "SchedulerTask",
                columns: new[] { "JobId", "SchedulerTime", "CreationTime" },
                filter: "\"TaskStatus\" = 8");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SchedulerTask_WaitToRun_JobId_Time",
                schema: "server",
                table: "SchedulerTask");
        }
    }
}
