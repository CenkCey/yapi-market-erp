using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSupportPriorityEvent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FromPriority",
                schema: "support",
                table: "SupportEvents",
                type: "varchar(16)",
                unicode: false,
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ToPriority",
                schema: "support",
                table: "SupportEvents",
                type: "varchar(16)",
                unicode: false,
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_SupportEvents_FromPriority",
                schema: "support",
                table: "SupportEvents",
                sql: "[FromPriority] IS NULL OR [FromPriority] IN ('LOW', 'NORMAL', 'HIGH')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SupportEvents_Priority_Pair",
                schema: "support",
                table: "SupportEvents",
                sql: "([EventType] = 'PRIORITY_CHANGED' AND [FromPriority] IS NOT NULL AND [ToPriority] IS NOT NULL) OR ([EventType] <> 'PRIORITY_CHANGED' AND [FromPriority] IS NULL AND [ToPriority] IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SupportEvents_ToPriority",
                schema: "support",
                table: "SupportEvents",
                sql: "[ToPriority] IS NULL OR [ToPriority] IN ('LOW', 'NORMAL', 'HIGH')");

            // The platform view lists columns explicitly, so it must be altered. The company never reads the old/new priority (ADR-057): no company view exists and the company contract is unchanged.
            migrationBuilder.Sql("EXEC(N'ALTER VIEW [platform].[SupportEventsView] AS SELECT [Id], [RequestId], [EventType], [FromStatus], [ToStatus], [FromPriority], [ToPriority], [ActorRealm], [ActorPlatformUserId], [ActorDisplayName], [TraceId], [OccurredAt] FROM [support].[SupportEvents]')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse (never drop) recorded priority values: restore a backup instead.
            migrationBuilder.Sql("IF EXISTS (SELECT 1 FROM [support].[SupportEvents] WHERE [EventType] = 'PRIORITY_CHANGED') THROW 50920, N'Down refused: PRIORITY_CHANGED events exist. Restore a backup instead.', 1;");
            migrationBuilder.Sql("EXEC(N'ALTER VIEW [platform].[SupportEventsView] AS SELECT [Id], [RequestId], [EventType], [FromStatus], [ToStatus], [ActorRealm], [ActorPlatformUserId], [ActorDisplayName], [TraceId], [OccurredAt] FROM [support].[SupportEvents]')");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SupportEvents_FromPriority",
                schema: "support",
                table: "SupportEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SupportEvents_Priority_Pair",
                schema: "support",
                table: "SupportEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SupportEvents_ToPriority",
                schema: "support",
                table: "SupportEvents");

            migrationBuilder.DropColumn(
                name: "FromPriority",
                schema: "support",
                table: "SupportEvents");

            migrationBuilder.DropColumn(
                name: "ToPriority",
                schema: "support",
                table: "SupportEvents");
        }
    }
}
