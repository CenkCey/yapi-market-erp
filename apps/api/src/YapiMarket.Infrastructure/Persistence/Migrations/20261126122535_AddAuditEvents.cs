using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAuditEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AuditEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false, defaultValueSql: "SYSUTCDATETIME()"),
                    ActorUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    EventType = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    EntityType = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    EntityId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    Changes = table.Column<string>(type: "nvarchar(max)", nullable: false, defaultValue: "[]"),
                    TraceId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditEvents", x => x.Id);
                    table.CheckConstraint("CK_AuditEvents_Changes_Json", "ISJSON([Changes]) = 1");
                    table.CheckConstraint("CK_AuditEvents_OccurredAt_Utc", "DATEPART(TZoffset, [OccurredAt]) = 0");
                    table.ForeignKey(
                        name: "FK_AuditEvents_Users_ActorUserId",
                        column: x => x.ActorUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AuditEvents_ActorUserId_Id",
                table: "AuditEvents",
                columns: new[] { "ActorUserId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_AuditEvents_EntityType_EntityId_Id",
                table: "AuditEvents",
                columns: new[] { "EntityType", "EntityId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_AuditEvents_EventType_Id",
                table: "AuditEvents",
                columns: new[] { "EventType", "Id" });

            // Hand-written part (ADR-055, same pattern as ADR-050): EF only records that the trigger exists. TRUNCATE is not caught by triggers; it needs ALTER, which grants v12 DENY.
            migrationBuilder.Sql(AppendOnlyTriggerSql);
        }

        /// <summary>Rejects every UPDATE and DELETE; wrapped in EXEC so it is legal in idempotent scripts.</summary>
        public const string AppendOnlyTriggerSql =
            "EXEC(N'CREATE TRIGGER [dbo].[TR_AuditEvents_AppendOnly] ON [dbo].[AuditEvents]\n" +
            "AFTER UPDATE, DELETE\n" +
            "AS\n" +
            "BEGIN\n" +
            "    SET NOCOUNT ON;\n" +
            "    THROW 50914, N''AuditEvents is append-only: UPDATE and DELETE are rejected (ADR-055).'', 1;\n" +
            "END')";


        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse (never delete) when audit rows exist: the log is a record. Restore a backup instead.
            migrationBuilder.Sql("IF EXISTS (SELECT 1 FROM [dbo].[AuditEvents]) THROW 50915, N'Down refused: audit events exist. Restore a backup instead.', 1;");

            migrationBuilder.DropTable(
                name: "AuditEvents");
        }
    }
}
