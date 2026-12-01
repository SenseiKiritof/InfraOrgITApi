using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfraOrgIt.Api.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class SqliteCertificates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Certificates",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Subject = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Issuer = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    SerialNumber = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Thumbprint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    NotBefore = table.Column<DateTime>(type: "TEXT", nullable: true),
                    NotAfter = table.Column<DateTime>(type: "TEXT", nullable: true),
                    SubjectAlternativeNames = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    KeyAlgorithm = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    HasPrivateKey = table.Column<bool>(type: "INTEGER", nullable: false),
                    Owner = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    AutoRenew = table.Column<bool>(type: "INTEGER", nullable: false),
                    RenewalDays = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 30),
                    EnvironmentLabel = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Certificates", x => x.Id);
                    table.CheckConstraint("CK_Certificates_Source", "`Source` IN ('Discovered','Imported','Acme','Generated')");
                    table.CheckConstraint("CK_Certificates_Status", "`Status` IN ('Valid','Expiring','Expired','Unknown')");
                });

            migrationBuilder.CreateTable(
                name: "CertificateTargets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CertificateId = table.Column<int>(type: "INTEGER", nullable: true),
                    ServedCertificateId = table.Column<int>(type: "INTEGER", nullable: true),
                    Host = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Port = table.Column<int>(type: "INTEGER", nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false),
                    SourceServerId = table.Column<int>(type: "INTEGER", nullable: true),
                    ProviderEnvironmentId = table.Column<int>(type: "INTEGER", nullable: true),
                    EnvironmentLabel = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    ProxyRouteId = table.Column<int>(type: "INTEGER", nullable: true),
                    ApplicationEnvironmentId = table.Column<int>(type: "INTEGER", nullable: true),
                    HaproxyInstanceId = table.Column<int>(type: "INTEGER", nullable: true),
                    MatchStatus = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    CheckStatus = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    LastCheckedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    ServedThumbprint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ServedIssuer = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    ServedNotBefore = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ServedNotAfter = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ServedSubjectAlternativeNames = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    ServedPem = table.Column<string>(type: "longtext", nullable: true),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    LastSeenAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CertificateTargets", x => x.Id);
                    table.CheckConstraint("CK_CertificateTargets_CheckStatus", "`CheckStatus` IN ('Ok','Expiring','Expired','Untrusted','HostnameMismatch','Unreachable','NoCertificate','Unknown')");
                    table.CheckConstraint("CK_CertificateTargets_MatchStatus", "`MatchStatus` IN ('Managed','Unmanaged','Mismatch','Unknown')");
                    table.CheckConstraint("CK_CertificateTargets_Source", "`Source` IN ('ProxyRoute','ApplicationEnvironment','HaproxyRoute','Manual')");
                    table.ForeignKey(
                        name: "FK_CertificateTargets_ApplicationEnvironments_ApplicationEnvironmentId",
                        column: x => x.ApplicationEnvironmentId,
                        principalTable: "ApplicationEnvironments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_CertificateTargets_Certificates_CertificateId",
                        column: x => x.CertificateId,
                        principalTable: "Certificates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_CertificateTargets_Certificates_ServedCertificateId",
                        column: x => x.ServedCertificateId,
                        principalTable: "Certificates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_CertificateTargets_HaproxyInstances_HaproxyInstanceId",
                        column: x => x.HaproxyInstanceId,
                        principalTable: "HaproxyInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_CertificateTargets_ProviderEnvironments_ProviderEnvironmentId",
                        column: x => x.ProviderEnvironmentId,
                        principalTable: "ProviderEnvironments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_CertificateTargets_ProxyRoutes_ProxyRouteId",
                        column: x => x.ProxyRouteId,
                        principalTable: "ProxyRoutes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_CertificateTargets_Servers_SourceServerId",
                        column: x => x.SourceServerId,
                        principalTable: "Servers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "CertificateVersions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CertificateId = table.Column<int>(type: "INTEGER", nullable: false),
                    Pem = table.Column<string>(type: "longtext", nullable: false),
                    Thumbprint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    NotBefore = table.Column<DateTime>(type: "TEXT", nullable: true),
                    NotAfter = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Issuer = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Subject = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CertificateVersions", x => x.Id);
                    table.CheckConstraint("CK_CertificateVersions_Source", "`Source` IN ('Discovered','Imported','Acme','Generated')");
                    table.ForeignKey(
                        name: "FK_CertificateVersions_Certificates_CertificateId",
                        column: x => x.CertificateId,
                        principalTable: "Certificates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CertificateTargets_ApplicationEnvironmentId",
                table: "CertificateTargets",
                column: "ApplicationEnvironmentId");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateTargets_CertificateId",
                table: "CertificateTargets",
                column: "CertificateId");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateTargets_CheckStatus",
                table: "CertificateTargets",
                column: "CheckStatus");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateTargets_HaproxyInstanceId",
                table: "CertificateTargets",
                column: "HaproxyInstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateTargets_Host_Port",
                table: "CertificateTargets",
                columns: new[] { "Host", "Port" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CertificateTargets_ProviderEnvironmentId",
                table: "CertificateTargets",
                column: "ProviderEnvironmentId");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateTargets_ProxyRouteId",
                table: "CertificateTargets",
                column: "ProxyRouteId");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateTargets_ServedCertificateId",
                table: "CertificateTargets",
                column: "ServedCertificateId");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateTargets_SourceServerId",
                table: "CertificateTargets",
                column: "SourceServerId");

            migrationBuilder.CreateIndex(
                name: "IX_CertificateVersions_CertificateId_Thumbprint",
                table: "CertificateVersions",
                columns: new[] { "CertificateId", "Thumbprint" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Certificates_Thumbprint",
                table: "Certificates",
                column: "Thumbprint");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CertificateTargets");

            migrationBuilder.DropTable(
                name: "CertificateVersions");

            migrationBuilder.DropTable(
                name: "Certificates");
        }
    }
}
