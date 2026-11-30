using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class SqliteCertificatesMenu : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.InsertData(
                table: "Menus",
                columns: new[] { "Id", "CreatedAt", "HideBackButton", "IsActive", "IsVisible", "Name", "Order", "ParentId", "Path", "UpdatedAt", "Version" },
                values: new object[] { 28, new DateTime(2026, 11, 30, 0, 0, 0, 0, DateTimeKind.Utc), true, true, true, "Certificati", 7, null, "/certificates", new DateTime(2026, 11, 30, 0, 0, 0, 0, DateTimeKind.Utc), 0 });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "Menus",
                keyColumn: "Id",
                keyValue: 28);
        }
    }
}
