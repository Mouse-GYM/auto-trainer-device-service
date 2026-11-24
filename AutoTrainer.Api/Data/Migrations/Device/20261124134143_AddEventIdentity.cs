using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AutoTrainer.Api.Data.Migrations.Device
{
    /// <inheritdoc />
    public partial class AddEventIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DetectorHistory_CreatedAt",
                table: "DetectorHistory");

            migrationBuilder.DropIndex(
                name: "IX_DetectorHistory_DetectorId_CreatedAt",
                table: "DetectorHistory");

            migrationBuilder.DropIndex(
                name: "IX_AlarmHistory_AlarmId_CreatedAt",
                table: "AlarmHistory");

            migrationBuilder.DropIndex(
                name: "IX_AlarmHistory_CreatedAt",
                table: "AlarmHistory");

            migrationBuilder.AddColumn<long>(
                name: "EventIndex",
                table: "DetectorHistory",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTime>(
                name: "OccurredAt",
                table: "DetectorHistory",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<long>(
                name: "NameEventIndex",
                table: "Animal",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NameOccurredAt",
                table: "Animal",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "EventIndex",
                table: "AlarmHistory",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTime>(
                name: "OccurredAt",
                table: "AlarmHistory",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.CreateTable(
                name: "EventLoadRun",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    StartedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Caller = table.Column<string>(type: "TEXT", nullable: false),
                    Day = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Outcome = table.Column<string>(type: "TEXT", nullable: false),
                    Message = table.Column<string>(type: "TEXT", nullable: true),
                    Recorded = table.Column<int>(type: "INTEGER", nullable: false),
                    Skipped = table.Column<int>(type: "INTEGER", nullable: false),
                    Failed = table.Column<int>(type: "INTEGER", nullable: false),
                    Conflicts = table.Column<int>(type: "INTEGER", nullable: false),
                    Problems = table.Column<int>(type: "INTEGER", nullable: false),
                    ResultJson = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventLoadRun", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DetectorHistory_DetectorId_OccurredAt",
                table: "DetectorHistory",
                columns: new[] { "DetectorId", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DetectorHistory_OccurredAt_EventIndex",
                table: "DetectorHistory",
                columns: new[] { "OccurredAt", "EventIndex" });

            migrationBuilder.CreateIndex(
                name: "IX_AlarmHistory_AlarmId_OccurredAt",
                table: "AlarmHistory",
                columns: new[] { "AlarmId", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AlarmHistory_OccurredAt_EventIndex",
                table: "AlarmHistory",
                columns: new[] { "OccurredAt", "EventIndex" });

            migrationBuilder.CreateIndex(
                name: "IX_EventLoadRun_StartedAt",
                table: "EventLoadRun",
                column: "StartedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EventLoadRun");

            migrationBuilder.DropIndex(
                name: "IX_DetectorHistory_DetectorId_OccurredAt",
                table: "DetectorHistory");

            migrationBuilder.DropIndex(
                name: "IX_DetectorHistory_OccurredAt_EventIndex",
                table: "DetectorHistory");

            migrationBuilder.DropIndex(
                name: "IX_AlarmHistory_AlarmId_OccurredAt",
                table: "AlarmHistory");

            migrationBuilder.DropIndex(
                name: "IX_AlarmHistory_OccurredAt_EventIndex",
                table: "AlarmHistory");

            migrationBuilder.DropColumn(
                name: "EventIndex",
                table: "DetectorHistory");

            migrationBuilder.DropColumn(
                name: "OccurredAt",
                table: "DetectorHistory");

            migrationBuilder.DropColumn(
                name: "NameEventIndex",
                table: "Animal");

            migrationBuilder.DropColumn(
                name: "NameOccurredAt",
                table: "Animal");

            migrationBuilder.DropColumn(
                name: "EventIndex",
                table: "AlarmHistory");

            migrationBuilder.DropColumn(
                name: "OccurredAt",
                table: "AlarmHistory");

            migrationBuilder.CreateIndex(
                name: "IX_DetectorHistory_CreatedAt",
                table: "DetectorHistory",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_DetectorHistory_DetectorId_CreatedAt",
                table: "DetectorHistory",
                columns: new[] { "DetectorId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AlarmHistory_AlarmId_CreatedAt",
                table: "AlarmHistory",
                columns: new[] { "AlarmId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AlarmHistory_CreatedAt",
                table: "AlarmHistory",
                column: "CreatedAt");
        }
    }
}
