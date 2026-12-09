using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class RemoveHaproxyInstanceServerIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_HaproxyInstances_ServerId",
                table: "HaproxyInstances");

            migrationBuilder.CreateIndex(
                name: "IX_HaproxyInstances_ServerId",
                table: "HaproxyInstances",
                column: "ServerId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_HaproxyInstances_ServerId",
                table: "HaproxyInstances");

            migrationBuilder.CreateIndex(
                name: "IX_HaproxyInstances_ServerId",
                table: "HaproxyInstances",
                column: "ServerId",
                unique: true);
        }
    }
}
