using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class SqliteDiagramVirtualHostsAndDependencies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_DiagramNodes_NodeType",
                table: "DiagramNodes");

            migrationBuilder.AddColumn<string>(
                name: "EntityKey",
                table: "DiagramNodes",
                type: "TEXT",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "ServerApplicationDependencies",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SourceServerApplicationId = table.Column<int>(type: "INTEGER", nullable: false),
                    Url = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Description = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ServerApplicationDependencies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ServerApplicationDependencies_ServerApplications_SourceServerApplicationId",
                        column: x => x.SourceServerApplicationId,
                        principalTable: "ServerApplications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DiagramNodes_DiagramId_NodeType_EntityId_EntityKey",
                table: "DiagramNodes",
                columns: new[] { "DiagramId", "NodeType", "EntityId", "EntityKey" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_DiagramNodes_NodeType",
                table: "DiagramNodes",
                sql: "`NodeType` IN ('Provider','ProviderEnvironment','Server','ServerApplication','VirtualHost')");

            migrationBuilder.CreateIndex(
                name: "IX_ServerApplicationDependencies_SourceServerApplicationId_Url",
                table: "ServerApplicationDependencies",
                columns: new[] { "SourceServerApplicationId", "Url" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ServerApplicationDependencies");

            migrationBuilder.DropIndex(
                name: "IX_DiagramNodes_DiagramId_NodeType_EntityId_EntityKey",
                table: "DiagramNodes");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DiagramNodes_NodeType",
                table: "DiagramNodes");

            migrationBuilder.DropColumn(
                name: "EntityKey",
                table: "DiagramNodes");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DiagramNodes_NodeType",
                table: "DiagramNodes",
                sql: "`NodeType` IN ('Provider','ProviderEnvironment','Server','ServerApplication')");
        }
    }
}
