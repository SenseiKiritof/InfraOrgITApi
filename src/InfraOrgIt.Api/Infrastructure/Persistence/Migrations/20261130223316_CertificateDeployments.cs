using System;
using Microsoft.EntityFrameworkCore.Migrations;
using MySql.EntityFrameworkCore.Metadata;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CertificateDeployments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CertificateDeployments",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySQL:ValueGenerationStrategy", MySQLValueGenerationStrategy.IdentityColumn),
                    CertificateId = table.Column<int>(type: "int", nullable: false),
                    CertificateVersionId = table.Column<int>(type: "int", nullable: true),
                    Kind = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    HaproxyInstanceId = table.Column<int>(type: "int", nullable: true),
                    ServerId = table.Column<int>(type: "int", nullable: true),
                    Path = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: true),
                    KeyPath = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: true),
                    StorageName = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: true),
                    ConfigPath = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: true),
                    Status = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    LastError = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: true),
                    LastDeployedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    LastDeployedBy = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CertificateDeployments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CertificateDeployments_CertificateVersions_CertificateVersio~",
                        column: x => x.CertificateVersionId,
                        principalTable: "CertificateVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_CertificateDeployments_Certificates_CertificateId",
                        column: x => x.CertificateId,
                        principalTable: "Certificates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CertificateDeployments_HaproxyInstances_HaproxyInstanceId",
                        column: x => x.HaproxyInstanceId,
                        principalTable: "HaproxyInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_CertificateDeployments_Servers_ServerId",
                        column: x => x.ServerId,
                        principalTable: "Servers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateDeployments_CertificateId",
                table: "CertificateDeployments",
                column: "CertificateId");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateDeployments_CertificateVersionId",
                table: "CertificateDeployments",
                column: "CertificateVersionId");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateDeployments_HaproxyInstanceId",
                table: "CertificateDeployments",
                column: "HaproxyInstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateDeployments_Kind_Status",
                table: "CertificateDeployments",
                columns: new[] { "Kind", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_CertificateDeployments_ServerId",
                table: "CertificateDeployments",
                column: "ServerId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CertificateDeployments");
        }
    }
}
