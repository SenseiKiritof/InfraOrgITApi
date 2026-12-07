using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class SqliteHaproxyServerRuntimeFlags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Backup",
                table: "HaproxyServerSnapshots",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Check",
                table: "HaproxyServerSnapshots",
                type: "TEXT",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Configured",
                table: "HaproxyServerSnapshots",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "Runtime",
                table: "HaproxyServerSnapshots",
                type: "INTEGER",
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
