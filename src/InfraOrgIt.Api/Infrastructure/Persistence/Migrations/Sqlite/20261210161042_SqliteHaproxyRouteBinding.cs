using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class SqliteHaproxyRouteBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HaproxyRouteBindings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    HaproxyInstanceId = table.Column<int>(type: "INTEGER", nullable: false),
                    HaproxyRouteSnapshotId = table.Column<int>(type: "INTEGER", nullable: false),
                    ProxyRouteId = table.Column<int>(type: "INTEGER", nullable: true),
                    Status = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    DecidedBy = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    DecidedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HaproxyRouteBindings", x => x.Id);
                    table.CheckConstraint("CK_HaproxyRouteBindings_Status", "`Status` IN ('Suggested','Confirmed','Ignored')");
                    table.ForeignKey(
                        name: "FK_HaproxyRouteBindings_HaproxyInstances_HaproxyInstanceId",
                        column: x => x.HaproxyInstanceId,
                        principalTable: "HaproxyInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_HaproxyRouteBindings_HaproxyRouteSnapshots_HaproxyRouteSnapshotId",
                        column: x => x.HaproxyRouteSnapshotId,
                        principalTable: "HaproxyRouteSnapshots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_HaproxyRouteBindings_ProxyRoutes_ProxyRouteId",
                        column: x => x.ProxyRouteId,
                        principalTable: "ProxyRoutes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_HaproxyRouteBindings_HaproxyInstanceId_HaproxyRouteSnapshotId",
                table: "HaproxyRouteBindings",
                columns: new[] { "HaproxyInstanceId", "HaproxyRouteSnapshotId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_HaproxyRouteBindings_HaproxyRouteSnapshotId",
                table: "HaproxyRouteBindings",
                column: "HaproxyRouteSnapshotId");

            migrationBuilder.CreateIndex(
                name: "IX_HaproxyRouteBindings_ProxyRouteId",
                table: "HaproxyRouteBindings",
                column: "ProxyRouteId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "HaproxyRouteBindings");
        }
    }
}
