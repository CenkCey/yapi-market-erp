using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformMfa : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "LastTotpTimeStep",
                schema: "platform",
                table: "PlatformUsers",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "MfaEnabledAt",
                schema: "platform",
                table: "PlatformUsers",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PendingTotpExpiresAt",
                schema: "platform",
                table: "PlatformUsers",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "PendingTotpSecretProtected",
                schema: "platform",
                table: "PlatformUsers",
                type: "varbinary(512)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RecoveryBatchId",
                schema: "platform",
                table: "PlatformUsers",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "TotpSecretProtected",
                schema: "platform",
                table: "PlatformUsers",
                type: "varbinary(512)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PlatformMfaChallenges",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PlatformUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserSecurityStamp = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    FailedAttempts = table.Column<byte>(type: "tinyint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlatformMfaChallenges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PlatformMfaChallenges_PlatformUsers_PlatformUserId",
                        column: x => x.PlatformUserId,
                        principalSchema: "platform",
                        principalTable: "PlatformUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PlatformRecoveryCodes",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PlatformUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CodeHash = table.Column<byte[]>(type: "binary(32)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UsedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlatformRecoveryCodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PlatformRecoveryCodes_PlatformUsers_PlatformUserId",
                        column: x => x.PlatformUserId,
                        principalSchema: "platform",
                        principalTable: "PlatformUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlatformUsers_Mfa_Secret",
                schema: "platform",
                table: "PlatformUsers",
                sql: "[MfaEnabledAt] IS NULL OR [TotpSecretProtected] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PlatformMfaChallenges_PlatformUserId",
                schema: "platform",
                table: "PlatformMfaChallenges",
                column: "PlatformUserId");

            migrationBuilder.CreateIndex(
                name: "UX_PlatformRecoveryCodes_User_Hash",
                schema: "platform",
                table: "PlatformRecoveryCodes",
                columns: new[] { "PlatformUserId", "CodeHash" },
                unique: true);

            // Hand-written part (ADR-057 P3): a recovery code is single use. Only UsedAt may change, and only from NULL to a value; DELETE is denied by grants v15.
            migrationBuilder.Sql("EXEC(N'CREATE TRIGGER [platform].[TR_PlatformRecoveryCodes_UseOnce] ON [platform].[PlatformRecoveryCodes]\nAFTER UPDATE\nAS\nBEGIN\n    SET NOCOUNT ON;\n    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON d.[Id] = i.[Id] WHERE d.[UsedAt] IS NOT NULL OR i.[UsedAt] IS NULL OR i.[PlatformUserId] <> d.[PlatformUserId] OR i.[BatchId] <> d.[BatchId] OR i.[CodeHash] <> d.[CodeHash] OR i.[CreatedAt] <> d.[CreatedAt])\n        THROW 50921, N''A recovery code can only change UsedAt from NULL to a value (ADR-057).'', 1;\nEND')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse (never drop) when challenge, recovery-code or enrolment data exist. Restore a backup instead, or clear MFA with the reset CLI first.
            migrationBuilder.Sql("IF EXISTS (SELECT 1 FROM [platform].[PlatformMfaChallenges]) OR EXISTS (SELECT 1 FROM [platform].[PlatformRecoveryCodes]) OR EXISTS (SELECT 1 FROM [platform].[PlatformUsers] WHERE [TotpSecretProtected] IS NOT NULL OR [PendingTotpSecretProtected] IS NOT NULL OR [MfaEnabledAt] IS NOT NULL) THROW 50922, N'Down refused: platform MFA data exist. Restore a backup instead.', 1;");
            migrationBuilder.DropTable(
                name: "PlatformMfaChallenges",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "PlatformRecoveryCodes",
                schema: "platform");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PlatformUsers_Mfa_Secret",
                schema: "platform",
                table: "PlatformUsers");

            migrationBuilder.DropColumn(
                name: "LastTotpTimeStep",
                schema: "platform",
                table: "PlatformUsers");

            migrationBuilder.DropColumn(
                name: "MfaEnabledAt",
                schema: "platform",
                table: "PlatformUsers");

            migrationBuilder.DropColumn(
                name: "PendingTotpExpiresAt",
                schema: "platform",
                table: "PlatformUsers");

            migrationBuilder.DropColumn(
                name: "PendingTotpSecretProtected",
                schema: "platform",
                table: "PlatformUsers");

            migrationBuilder.DropColumn(
                name: "RecoveryBatchId",
                schema: "platform",
                table: "PlatformUsers");

            migrationBuilder.DropColumn(
                name: "TotpSecretProtected",
                schema: "platform",
                table: "PlatformUsers");
        }
    }
}
