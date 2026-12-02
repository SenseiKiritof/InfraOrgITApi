using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class SqliteHostMetrics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ServerMetricSamples",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ServerId = table.Column<int>(type: "INTEGER", nullable: false),
                    CapturedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ResolutionMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    Bucket = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CpuPercent = table.Column<double>(type: "REAL", nullable: false),
                    CpuCores = table.Column<int>(type: "INTEGER", nullable: false),
                    MemoryTotalMb = table.Column<long>(type: "INTEGER", nullable: false),
                    MemoryUsedMb = table.Column<long>(type: "INTEGER", nullable: false),
                    SwapTotalMb = table.Column<long>(type: "INTEGER", nullable: false),
                    SwapUsedMb = table.Column<long>(type: "INTEGER", nullable: false),
                    DiskTotalGb = table.Column<double>(type: "REAL", nullable: false),
                    DiskUsedGb = table.Column<double>(type: "REAL", nullable: false),
                    Load1 = table.Column<double>(type: "REAL", nullable: false),
                    Load5 = table.Column<double>(type: "REAL", nullable: false),
                    Load15 = table.Column<double>(type: "REAL", nullable: false),
                    UptimeSeconds = table.Column<long>(type: "INTEGER", nullable: false),
                    ProcessCount = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ServerMetricSamples", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ServerMetricSamples_Servers_ServerId",
                        column: x => x.ServerId,
                        principalTable: "Servers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ServerMetricSamples_ResolutionMinutes_Bucket",
                table: "ServerMetricSamples",
                columns: new[] { "ResolutionMinutes", "Bucket" });

            migrationBuilder.CreateIndex(
                name: "IX_ServerMetricSamples_ServerId_ResolutionMinutes_Bucket",
                table: "ServerMetricSamples",
                columns: new[] { "ServerId", "ResolutionMinutes", "Bucket" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ServerMetricSamples");
        }
    }
}
