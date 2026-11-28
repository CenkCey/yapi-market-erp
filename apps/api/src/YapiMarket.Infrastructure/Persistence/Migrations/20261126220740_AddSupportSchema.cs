using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSupportSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "platform");

            migrationBuilder.EnsureSchema(
                name: "support");

            migrationBuilder.CreateTable(
                name: "PlatformUsers",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    NormalizedUserName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    DisplayName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    PasswordHash = table.Column<string>(type: "varchar(256)", unicode: false, maxLength: 256, nullable: false),
                    SecurityStamp = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    Role = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    MustChangePassword = table.Column<bool>(type: "bit", nullable: false),
                    AccessFailedCount = table.Column<int>(type: "int", nullable: false),
                    LockoutEnd = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlatformUsers", x => x.Id);
                    table.CheckConstraint("CK_PlatformUsers_Role", "[Role] IN ('SupportAgent')");
                });

            migrationBuilder.CreateTable(
                name: "SupportRequests",
                schema: "support",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Number = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RequesterUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequesterDisplayName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RequesterRoles = table.Column<string>(type: "varchar(200)", unicode: false, maxLength: 200, nullable: false),
                    Category = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    Priority = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    Title = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Status = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ClientChannel = table.Column<string>(type: "varchar(8)", unicode: false, maxLength: 8, nullable: false),
                    AppVersion = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: true),
                    Route = table.Column<string>(type: "varchar(200)", unicode: false, maxLength: 200, nullable: true),
                    LastTraceId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupportRequests", x => x.Id);
                    table.CheckConstraint("CK_SupportRequests_Category", "[Category] IN ('ERROR', 'QUESTION', 'REQUEST', 'OTHER')");
                    table.CheckConstraint("CK_SupportRequests_ClientChannel", "[ClientChannel] IN ('web', 'mobile')");
                    table.CheckConstraint("CK_SupportRequests_Priority", "[Priority] IN ('LOW', 'NORMAL', 'HIGH')");
                    table.CheckConstraint("CK_SupportRequests_Route_NoQuery", "[Route] IS NULL OR ([Route] NOT LIKE '%?%' AND [Route] NOT LIKE '%#%')");
                    table.CheckConstraint("CK_SupportRequests_Status", "[Status] IN ('OPEN', 'IN_PROGRESS', 'WAITING_ON_CUSTOMER', 'RESOLVED', 'CLOSED')");
                    table.CheckConstraint("CK_SupportRequests_Title_Length", "LEN([Title]) BETWEEN 1 AND 120");
                    table.CheckConstraint("CK_SupportRequests_Version_Positive", "[Version] >= 1");
                    table.ForeignKey(
                        name: "FK_SupportRequests_Users_RequesterUserId",
                        column: x => x.RequesterUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PlatformSessions",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PlatformUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IdleExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    AbsoluteExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RevokedReason = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: true),
                    UserSecurityStamp = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlatformSessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PlatformSessions_PlatformUsers_PlatformUserId",
                        column: x => x.PlatformUserId,
                        principalSchema: "platform",
                        principalTable: "PlatformUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SupportEvents",
                schema: "support",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RequestId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EventType = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    FromStatus = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: true),
                    ToStatus = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: true),
                    ActorRealm = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ActorPlatformUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ActorDisplayName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    TraceId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupportEvents", x => x.Id);
                    table.CheckConstraint("CK_SupportEvents_Realm_Actor", "([ActorRealm] = 'COMPANY' AND [ActorUserId] IS NOT NULL AND [ActorPlatformUserId] IS NULL) OR ([ActorRealm] = 'PLATFORM' AND [ActorPlatformUserId] IS NOT NULL AND [ActorUserId] IS NULL)");
                    table.ForeignKey(
                        name: "FK_SupportEvents_PlatformUsers_ActorPlatformUserId",
                        column: x => x.ActorPlatformUserId,
                        principalSchema: "platform",
                        principalTable: "PlatformUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SupportEvents_SupportRequests_RequestId",
                        column: x => x.RequestId,
                        principalSchema: "support",
                        principalTable: "SupportRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SupportEvents_Users_ActorUserId",
                        column: x => x.ActorUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SupportMessages",
                schema: "support",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RequestId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AuthorRealm = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    AuthorUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    AuthorPlatformUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    AuthorDisplayName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Body = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupportMessages", x => x.Id);
                    table.CheckConstraint("CK_SupportMessages_Body_Length", "LEN([Body]) BETWEEN 1 AND 4000");
                    table.CheckConstraint("CK_SupportMessages_Realm_Author", "([AuthorRealm] = 'COMPANY' AND [AuthorUserId] IS NOT NULL AND [AuthorPlatformUserId] IS NULL) OR ([AuthorRealm] = 'PLATFORM' AND [AuthorPlatformUserId] IS NOT NULL AND [AuthorUserId] IS NULL)");
                    table.ForeignKey(
                        name: "FK_SupportMessages_PlatformUsers_AuthorPlatformUserId",
                        column: x => x.AuthorPlatformUserId,
                        principalSchema: "platform",
                        principalTable: "PlatformUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SupportMessages_SupportRequests_RequestId",
                        column: x => x.RequestId,
                        principalSchema: "support",
                        principalTable: "SupportRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SupportMessages_Users_AuthorUserId",
                        column: x => x.AuthorUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformSessions_PlatformUserId",
                schema: "platform",
                table: "PlatformSessions",
                column: "PlatformUserId");

            migrationBuilder.CreateIndex(
                name: "UX_PlatformUsers_NormalizedUserName",
                schema: "platform",
                table: "PlatformUsers",
                column: "NormalizedUserName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SupportEvents_ActorPlatformUserId",
                schema: "support",
                table: "SupportEvents",
                column: "ActorPlatformUserId");

            migrationBuilder.CreateIndex(
                name: "IX_SupportEvents_ActorUserId",
                schema: "support",
                table: "SupportEvents",
                column: "ActorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_SupportEvents_RequestId_Id",
                schema: "support",
                table: "SupportEvents",
                columns: new[] { "RequestId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SupportMessages_AuthorPlatformUserId",
                schema: "support",
                table: "SupportMessages",
                column: "AuthorPlatformUserId");

            migrationBuilder.CreateIndex(
                name: "IX_SupportMessages_AuthorUserId",
                schema: "support",
                table: "SupportMessages",
                column: "AuthorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_SupportMessages_RequestId_Id",
                schema: "support",
                table: "SupportMessages",
                columns: new[] { "RequestId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SupportRequests_RequesterUserId_CreatedAt",
                schema: "support",
                table: "SupportRequests",
                columns: new[] { "RequesterUserId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_SupportRequests_Status_UpdatedAt",
                schema: "support",
                table: "SupportRequests",
                columns: new[] { "Status", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_SupportRequests_Number",
                schema: "support",
                table: "SupportRequests",
                column: "Number",
                unique: true);

            // Hand-written part (ADR-057): append-only triggers and the platform views. EXEC keeps CREATE legal inside idempotent scripts.
            migrationBuilder.Sql(AppendOnlyTriggerSql("SupportMessages", "AuthorRealm"));
            migrationBuilder.Sql(AppendOnlyTriggerSql("SupportEvents", "ActorRealm"));
            migrationBuilder.Sql(ViewRequestsSql);
            migrationBuilder.Sql(ViewMessagesSql);
            migrationBuilder.Sql(ViewEventsSql);
        }

        // Append-only (UPDATE/DELETE rejected) and realm binding on INSERT: PLATFORM rows only outside role YapiMarketRuntime, COMPANY rows only outside role YapiMarketPlatform
        // (an admin or migration login is in neither role). With the CHECK on the author/actor id columns this stops either principal forging the other realm.
        private static string AppendOnlyTriggerSql(string table, string realm) =>
            $"EXEC(N'CREATE TRIGGER [support].[TR_{table}_AppendOnly] ON [support].[{table}]\nAFTER INSERT, UPDATE, DELETE\nAS\nBEGIN\n    SET NOCOUNT ON;\n" +
            $"    IF EXISTS (SELECT 1 FROM deleted) THROW 50916, N''{table} is append-only: UPDATE and DELETE are rejected (ADR-057).'', 1;\n" +
            $"    IF EXISTS (SELECT 1 FROM inserted WHERE [{realm}] = ''PLATFORM'') AND IS_MEMBER(N''YapiMarketRuntime'') = 1 THROW 50918, N''The company runtime cannot write PLATFORM rows (ADR-057).'', 1;\n" +
            $"    IF EXISTS (SELECT 1 FROM inserted WHERE [{realm}] = ''COMPANY'') AND IS_MEMBER(N''YapiMarketPlatform'') = 1 THROW 50919, N''The platform principal cannot write COMPANY rows (ADR-057).'', 1;\n" +
            "END')";

        // The views omit every company user id (RequesterUserId, AuthorUserId, ActorUserId): the platform principal reads only these (grants v14).
        private const string ViewRequestsSql =
            "EXEC(N'CREATE VIEW [platform].[SupportRequestsView] AS SELECT [Id], [Number], [RequesterDisplayName], [RequesterRoles], [Category], [Priority], [Title], [Status], [Version], [CreatedAt], [UpdatedAt], [ClientChannel], [AppVersion], [Route], [LastTraceId] FROM [support].[SupportRequests]')";

        private const string ViewMessagesSql =
            "EXEC(N'CREATE VIEW [platform].[SupportMessagesView] AS SELECT [Id], [RequestId], [AuthorRealm], [AuthorPlatformUserId], [AuthorDisplayName], [Body], [CreatedAt] FROM [support].[SupportMessages]')";

        private const string ViewEventsSql =
            "EXEC(N'CREATE VIEW [platform].[SupportEventsView] AS SELECT [Id], [RequestId], [EventType], [FromStatus], [ToStatus], [ActorRealm], [ActorPlatformUserId], [ActorDisplayName], [TraceId], [OccurredAt] FROM [support].[SupportEvents]')";

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse (never delete) when support rows exist: they are a record. Restore a backup instead. The empty schemas stay.
            migrationBuilder.Sql("IF EXISTS (SELECT 1 FROM [support].[SupportRequests]) OR EXISTS (SELECT 1 FROM [platform].[PlatformUsers]) THROW 50917, N'Down refused: support requests or platform users exist. Restore a backup instead.', 1;");
            migrationBuilder.Sql("DROP VIEW [platform].[SupportEventsView]; DROP VIEW [platform].[SupportMessagesView]; DROP VIEW [platform].[SupportRequestsView];");

            migrationBuilder.DropTable(
                name: "PlatformSessions",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "SupportEvents",
                schema: "support");

            migrationBuilder.DropTable(
                name: "SupportMessages",
                schema: "support");

            migrationBuilder.DropTable(
                name: "PlatformUsers",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "SupportRequests",
                schema: "support");
        }
    }
}
