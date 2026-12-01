using System;
using Microsoft.EntityFrameworkCore.Migrations;
using MySql.EntityFrameworkCore.Metadata;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CertificateKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CertificateKeys",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySQL:ValueGenerationStrategy", MySQLValueGenerationStrategy.IdentityColumn),
                    CertificateId = table.Column<int>(type: "int", nullable: false),
                    CertificateVersionId = table.Column<int>(type: "int", nullable: false),
                    Ciphertext = table.Column<string>(type: "longtext", nullable: false),
                    KeyVersion = table.Column<int>(type: "int", nullable: false),
                    Purpose = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false, defaultValue: "Deploy"),
                    RetainUntil = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    CreatedBy = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: true),
                    LastAccessedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CertificateKeys", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CertificateKeys_CertificateVersions_CertificateVersionId",
                        column: x => x.CertificateVersionId,
                        principalTable: "CertificateVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CertificateKeys_Certificates_CertificateId",
                        column: x => x.CertificateId,
                        principalTable: "Certificates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateKeys_CertificateId",
                table: "CertificateKeys",
                column: "CertificateId");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateKeys_CertificateVersionId_Purpose",
                table: "CertificateKeys",
                columns: new[] { "CertificateVersionId", "Purpose" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CertificateKeys_RetainUntil",
                table: "CertificateKeys",
                column: "RetainUntil");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CertificateKeys");
        }
    }
}
