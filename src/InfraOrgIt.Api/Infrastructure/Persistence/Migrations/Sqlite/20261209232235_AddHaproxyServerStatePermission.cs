using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class AddHaproxyServerStatePermission : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_McpGrants_Action",
                table: "McpGrants");

            migrationBuilder.DropCheckConstraint(
                name: "CK_McpAgentPermissions_Action",
                table: "McpAgentPermissions");

            migrationBuilder.AddCheckConstraint(
                name: "CK_McpGrants_Action",
                table: "McpGrants",
                sql: "`Action` IN ('reachability.run','actions.run','haproxy.server-state','*')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_McpAgentPermissions_Action",
                table: "McpAgentPermissions",
                sql: "`Action` IN ('reachability.run','actions.run','haproxy.server-state','*')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_McpGrants_Action",
                table: "McpGrants");

            migrationBuilder.DropCheckConstraint(
                name: "CK_McpAgentPermissions_Action",
                table: "McpAgentPermissions");

            migrationBuilder.AddCheckConstraint(
                name: "CK_McpGrants_Action",
                table: "McpGrants",
                sql: "`Action` IN ('reachability.run','actions.run','*')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_McpAgentPermissions_Action",
                table: "McpAgentPermissions",
                sql: "`Action` IN ('reachability.run','actions.run','*')");
        }
    }
}
