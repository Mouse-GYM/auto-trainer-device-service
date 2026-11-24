using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AutoTrainer.Api.Data.Migrations.Animal
{
    /// <inheritdoc />
    public partial class AddEventIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "BatchAnalysisAssignedAt",
                table: "Trial",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "IntertrialDetectionErrorAt",
                table: "Trial",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "IntertrialDetectionSaveErrorAt",
                table: "Trial",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "IntertrialPelletShiftAt",
                table: "Trial",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "IntertrialSegmentationErrorAt",
                table: "Trial",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "IntertrialSegmentationSaveErrorAt",
                table: "Trial",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "FirstEventAt",
                table: "Session",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<int>(
                name: "ChangedField",
                table: "ReachStatusTotal",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "EventIndex",
                table: "ReachStatusTotal",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTime>(
                name: "OccurredAt",
                table: "ReachStatusTotal",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<int>(
                name: "ChangedField",
                table: "ReachStatusDay",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "EventIndex",
                table: "ReachStatusDay",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTime>(
                name: "OccurredAt",
                table: "ReachStatusDay",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<DateTime>(
                name: "OccurredAt",
                table: "RawReachEvent",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<DateTime>(
                name: "OccurredAt",
                table: "OtherReachEvent",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<long>(
                name: "EventIndex",
                table: "IntertrialResult",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTime>(
                name: "OccurredAt",
                table: "IntertrialResult",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<DateTime>(
                name: "OccurredAt",
                table: "HandReachEvent",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<long>(
                name: "EventIndex",
                table: "AutoClampAttempt",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTime>(
                name: "OccurredAt",
                table: "AutoClampAttempt",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<long>(
                name: "EventIndex",
                table: "AnimalHistory",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTime>(
                name: "OccurredAt",
                table: "AnimalHistory",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.CreateIndex(
                name: "IX_Session_FirstEventAt",
                table: "Session",
                column: "FirstEventAt");

            migrationBuilder.CreateIndex(
                name: "IX_ReachStatusTotal_OccurredAt_EventIndex",
                table: "ReachStatusTotal",
                columns: new[] { "OccurredAt", "EventIndex" });

            migrationBuilder.CreateIndex(
                name: "IX_ReachStatusDay_Day_OccurredAt",
                table: "ReachStatusDay",
                columns: new[] { "Day", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReachStatusDay_OccurredAt_EventIndex",
                table: "ReachStatusDay",
                columns: new[] { "OccurredAt", "EventIndex" });

            migrationBuilder.CreateIndex(
                name: "IX_RawReachEvent_OccurredAt",
                table: "RawReachEvent",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_OtherReachEvent_OccurredAt",
                table: "OtherReachEvent",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_IntertrialResult_OccurredAt",
                table: "IntertrialResult",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_HandReachEvent_OccurredAt",
                table: "HandReachEvent",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_AutoClampAttempt_OccurredAt_EventIndex",
                table: "AutoClampAttempt",
                columns: new[] { "OccurredAt", "EventIndex" });

            migrationBuilder.CreateIndex(
                name: "IX_AnimalHistory_OccurredAt_EventIndex",
                table: "AnimalHistory",
                columns: new[] { "OccurredAt", "EventIndex" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Session_FirstEventAt",
                table: "Session");

            migrationBuilder.DropIndex(
                name: "IX_ReachStatusTotal_OccurredAt_EventIndex",
                table: "ReachStatusTotal");

            migrationBuilder.DropIndex(
                name: "IX_ReachStatusDay_Day_OccurredAt",
                table: "ReachStatusDay");

            migrationBuilder.DropIndex(
                name: "IX_ReachStatusDay_OccurredAt_EventIndex",
                table: "ReachStatusDay");

            migrationBuilder.DropIndex(
                name: "IX_RawReachEvent_OccurredAt",
                table: "RawReachEvent");

            migrationBuilder.DropIndex(
                name: "IX_OtherReachEvent_OccurredAt",
                table: "OtherReachEvent");

            migrationBuilder.DropIndex(
                name: "IX_IntertrialResult_OccurredAt",
                table: "IntertrialResult");

            migrationBuilder.DropIndex(
                name: "IX_HandReachEvent_OccurredAt",
                table: "HandReachEvent");

            migrationBuilder.DropIndex(
                name: "IX_AutoClampAttempt_OccurredAt_EventIndex",
                table: "AutoClampAttempt");

            migrationBuilder.DropIndex(
                name: "IX_AnimalHistory_OccurredAt_EventIndex",
                table: "AnimalHistory");

            migrationBuilder.DropColumn(
                name: "BatchAnalysisAssignedAt",
                table: "Trial");

            migrationBuilder.DropColumn(
                name: "IntertrialDetectionErrorAt",
                table: "Trial");

            migrationBuilder.DropColumn(
                name: "IntertrialDetectionSaveErrorAt",
                table: "Trial");

            migrationBuilder.DropColumn(
                name: "IntertrialPelletShiftAt",
                table: "Trial");

            migrationBuilder.DropColumn(
                name: "IntertrialSegmentationErrorAt",
                table: "Trial");

            migrationBuilder.DropColumn(
                name: "IntertrialSegmentationSaveErrorAt",
                table: "Trial");

            migrationBuilder.DropColumn(
                name: "FirstEventAt",
                table: "Session");

            migrationBuilder.DropColumn(
                name: "ChangedField",
                table: "ReachStatusTotal");

            migrationBuilder.DropColumn(
                name: "EventIndex",
                table: "ReachStatusTotal");

            migrationBuilder.DropColumn(
                name: "OccurredAt",
                table: "ReachStatusTotal");

            migrationBuilder.DropColumn(
                name: "ChangedField",
                table: "ReachStatusDay");

            migrationBuilder.DropColumn(
                name: "EventIndex",
                table: "ReachStatusDay");

            migrationBuilder.DropColumn(
                name: "OccurredAt",
                table: "ReachStatusDay");

            migrationBuilder.DropColumn(
                name: "OccurredAt",
                table: "RawReachEvent");

            migrationBuilder.DropColumn(
                name: "OccurredAt",
                table: "OtherReachEvent");

            migrationBuilder.DropColumn(
                name: "EventIndex",
                table: "IntertrialResult");

            migrationBuilder.DropColumn(
                name: "OccurredAt",
                table: "IntertrialResult");

            migrationBuilder.DropColumn(
                name: "OccurredAt",
                table: "HandReachEvent");

            migrationBuilder.DropColumn(
                name: "EventIndex",
                table: "AutoClampAttempt");

            migrationBuilder.DropColumn(
                name: "OccurredAt",
                table: "AutoClampAttempt");

            migrationBuilder.DropColumn(
                name: "EventIndex",
                table: "AnimalHistory");

            migrationBuilder.DropColumn(
                name: "OccurredAt",
                table: "AnimalHistory");
        }
    }
}
