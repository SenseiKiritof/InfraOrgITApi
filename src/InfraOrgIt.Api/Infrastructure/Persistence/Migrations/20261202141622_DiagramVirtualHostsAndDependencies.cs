using System;
using Microsoft.EntityFrameworkCore.Migrations;
using MySql.EntityFrameworkCore.Metadata;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DiagramVirtualHostsAndDependencies : Migration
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
                type: "varchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "ServerApplicationDependencies",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySQL:ValueGenerationStrategy", MySQLValueGenerationStrategy.IdentityColumn),
                    SourceServerApplicationId = table.Column<int>(type: "int", nullable: false),
                    Url = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: false),
                    Description = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ServerApplicationDependencies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ServerApplicationDependencies_ServerApplications_SourceServe~",
                        column: x => x.SourceServerApplicationId,
                        principalTable: "ServerApplications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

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
