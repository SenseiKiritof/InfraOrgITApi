using System;
using Microsoft.EntityFrameworkCore.Migrations;
using MySql.EntityFrameworkCore.Metadata;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AcmeOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AcmeAccounts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySQL:ValueGenerationStrategy", MySQLValueGenerationStrategy.IdentityColumn),
                    DirectoryUrl = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: false),
                    Email = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    EncryptedAccountKey = table.Column<string>(type: "longtext", nullable: false),
                    KeyVersion = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AcmeAccounts", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "AcmeOrders",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySQL:ValueGenerationStrategy", MySQLValueGenerationStrategy.IdentityColumn),
                    CertificateId = table.Column<int>(type: "int", nullable: false),
                    AcmeAccountId = table.Column<int>(type: "int", nullable: false),
                    DirectoryUrl = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: false),
                    Email = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    Domains = table.Column<string>(type: "varchar(1000)", maxLength: 1000, nullable: false),
                    ChallengeType = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false, defaultValue: "Dns01"),
                    Status = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false, defaultValue: "Pending"),
                    OrderUrl = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: true),
                    EncryptedPrivateKey = table.Column<string>(type: "longtext", nullable: true),
                    PrivateKeyKeyVersion = table.Column<int>(type: "int", nullable: false),
                    KeyAlgorithm = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: true),
                    Error = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    LastAttemptAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AcmeOrders", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AcmeOrders_AcmeAccounts_AcmeAccountId",
                        column: x => x.AcmeAccountId,
                        principalTable: "AcmeAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AcmeOrders_Certificates_CertificateId",
                        column: x => x.CertificateId,
                        principalTable: "Certificates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "AcmeChallenges",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySQL:ValueGenerationStrategy", MySQLValueGenerationStrategy.IdentityColumn),
                    AcmeOrderId = table.Column<int>(type: "int", nullable: false),
                    Domain = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    Type = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false, defaultValue: "Dns01"),
                    Token = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: false),
                    KeyAuthorization = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: false),
                    TxtRecordName = table.Column<string>(type: "varchar(300)", maxLength: 300, nullable: false),
                    TxtRecordValue = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: false),
                    Status = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false, defaultValue: "Pending"),
                    Error = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AcmeChallenges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AcmeChallenges_AcmeOrders_AcmeOrderId",
                        column: x => x.AcmeOrderId,
                        principalTable: "AcmeOrders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_AcmeAccounts_DirectoryUrl_Email",
                table: "AcmeAccounts",
                columns: new[] { "DirectoryUrl", "Email" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AcmeChallenges_AcmeOrderId",
                table: "AcmeChallenges",
                column: "AcmeOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_AcmeOrders_AcmeAccountId",
                table: "AcmeOrders",
                column: "AcmeAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_AcmeOrders_CertificateId",
                table: "AcmeOrders",
                column: "CertificateId");

            migrationBuilder.CreateIndex(
                name: "IX_AcmeOrders_Status",
                table: "AcmeOrders",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_AcmeOrders_Status_CreatedAt",
                table: "AcmeOrders",
                columns: new[] { "Status", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AcmeChallenges");

            migrationBuilder.DropTable(
                name: "AcmeOrders");

            migrationBuilder.DropTable(
                name: "AcmeAccounts");
        }
    }
}
