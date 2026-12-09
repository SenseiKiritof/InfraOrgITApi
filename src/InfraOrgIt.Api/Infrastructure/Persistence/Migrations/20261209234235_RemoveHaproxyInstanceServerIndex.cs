using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemoveHaproxyInstanceServerIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // MySQL keeps the foreign key on ServerId using this index: create a
            // temporary non-unique index before dropping the unique one.
            migrationBuilder.CreateIndex(
                name: "IX_HaproxyInstances_ServerId_Temp",
                table: "HaproxyInstances",
                column: "ServerId");

            migrationBuilder.DropIndex(
                name: "IX_HaproxyInstances_ServerId",
                table: "HaproxyInstances");

            migrationBuilder.CreateIndex(
                name: "IX_HaproxyInstances_ServerId",
                table: "HaproxyInstances",
                column: "ServerId");

            migrationBuilder.DropIndex(
                name: "IX_HaproxyInstances_ServerId_Temp",
                table: "HaproxyInstances");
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
