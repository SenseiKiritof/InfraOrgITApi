using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HaproxyServerRuntimeFlags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Backup",
                table: "HaproxyServerSnapshots",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Check",
                table: "HaproxyServerSnapshots",
                type: "varchar(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Configured",
                table: "HaproxyServerSnapshots",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "Runtime",
                table: "HaproxyServerSnapshots",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Backup",
                table: "HaproxyServerSnapshots");

            migrationBuilder.DropColumn(
                name: "Check",
                table: "HaproxyServerSnapshots");

            migrationBuilder.DropColumn(
                name: "Configured",
                table: "HaproxyServerSnapshots");

            migrationBuilder.DropColumn(
                name: "Runtime",
                table: "HaproxyServerSnapshots");
        }
    }
}
