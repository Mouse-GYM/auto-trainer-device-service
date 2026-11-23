using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AutoTrainer.Api.Data.Migrations.Animal
{
    /// <inheritdoc />
    public partial class AddAutoClampAttempt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AutoClampAttempt",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SessionId = table.Column<int>(type: "INTEGER", nullable: true),
                    EngagedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    EngagedIntensity = table.Column<double>(type: "REAL", nullable: true),
                    ReleaseTonePlayedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ReleaseToneFrequency = table.Column<double>(type: "REAL", nullable: true),
                    ReleaseToneDuration = table.Column<double>(type: "REAL", nullable: true),
                    PreDisengagedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    PreDisengageIntensity = table.Column<double>(type: "REAL", nullable: true),
                    DisengagedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    DisengagedIntensity = table.Column<double>(type: "REAL", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DeletedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AutoClampAttempt", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AutoClampAttempt_Session_SessionId",
                        column: x => x.SessionId,
                        principalTable: "Session",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_AutoClampAttempt_SessionId",
                table: "AutoClampAttempt",
                column: "SessionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AutoClampAttempt");
        }
    }
}
