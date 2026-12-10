using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class SqliteHaproxyClusterApply : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_HaproxyChangePlans_Status",
                table: "HaproxyChangePlans");

            migrationBuilder.AddColumn<int>(
                name: "ClusterId",
                table: "HaproxyChangePlans",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NodeState",
                table: "HaproxyChangePlans",
                type: "TEXT",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ParentPlanId",
                table: "HaproxyChangePlans",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_HaproxyChangePlans_ClusterId",
                table: "HaproxyChangePlans",
                column: "ClusterId");

            migrationBuilder.CreateIndex(
                name: "IX_HaproxyChangePlans_ParentPlanId",
                table: "HaproxyChangePlans",
                column: "ParentPlanId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_HaproxyChangePlans_NodeState",
                table: "HaproxyChangePlans",
                sql: "`NodeState` IS NULL OR `NodeState` IN ('Pending','Applied','Failed','RolledBack','RollbackFailed')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_HaproxyChangePlans_Status",
                table: "HaproxyChangePlans",
                sql: "`Status` IN ('Pending','Applied','Error','Expired','RollbackFailed')");

            migrationBuilder.AddForeignKey(
                name: "FK_HaproxyChangePlans_HaproxyChangePlans_ParentPlanId",
                table: "HaproxyChangePlans",
                column: "ParentPlanId",
                principalTable: "HaproxyChangePlans",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_HaproxyChangePlans_HaproxyClusters_ClusterId",
                table: "HaproxyChangePlans",
                column: "ClusterId",
                principalTable: "HaproxyClusters",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_HaproxyChangePlans_HaproxyChangePlans_ParentPlanId",
                table: "HaproxyChangePlans");

            migrationBuilder.DropForeignKey(
                name: "FK_HaproxyChangePlans_HaproxyClusters_ClusterId",
                table: "HaproxyChangePlans");

            migrationBuilder.DropIndex(
                name: "IX_HaproxyChangePlans_ClusterId",
                table: "HaproxyChangePlans");

            migrationBuilder.DropIndex(
                name: "IX_HaproxyChangePlans_ParentPlanId",
                table: "HaproxyChangePlans");

            migrationBuilder.DropCheckConstraint(
                name: "CK_HaproxyChangePlans_NodeState",
                table: "HaproxyChangePlans");

            migrationBuilder.DropCheckConstraint(
                name: "CK_HaproxyChangePlans_Status",
                table: "HaproxyChangePlans");

            migrationBuilder.DropColumn(
                name: "ClusterId",
                table: "HaproxyChangePlans");

            migrationBuilder.DropColumn(
                name: "NodeState",
                table: "HaproxyChangePlans");

            migrationBuilder.DropColumn(
                name: "ParentPlanId",
                table: "HaproxyChangePlans");

            migrationBuilder.AddCheckConstraint(
                name: "CK_HaproxyChangePlans_Status",
                table: "HaproxyChangePlans",
                sql: "`Status` IN ('Pending','Applied','Error','Expired')");
        }
    }
}
