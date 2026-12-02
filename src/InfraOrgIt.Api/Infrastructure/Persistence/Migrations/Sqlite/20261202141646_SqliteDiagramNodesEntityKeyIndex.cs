using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class SqliteDiagramNodesEntityKeyIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DiagramNodes_DiagramId_NodeType_EntityId",
                table: "DiagramNodes");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_DiagramNodes_DiagramId_NodeType_EntityId",
                table: "DiagramNodes",
                columns: new[] { "DiagramId", "NodeType", "EntityId" },
                unique: true);
        }
    }
}
