using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HardenPlatformMfaChallenge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Hand-written (ADR-057): a consumed challenge can never be un-consumed (replay protection). No model change.
            migrationBuilder.Sql("EXEC(N'CREATE TRIGGER [platform].[TR_PlatformMfaChallenges_NoUnconsume] ON [platform].[PlatformMfaChallenges]\nAFTER UPDATE\nAS\nBEGIN\n    SET NOCOUNT ON;\n    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON d.[Id] = i.[Id] WHERE d.[ConsumedAt] IS NOT NULL AND i.[ConsumedAt] IS NULL)\n        THROW 50923, N''A consumed MFA challenge cannot be un-consumed (ADR-057).'', 1;\nEND')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER [platform].[TR_PlatformMfaChallenges_NoUnconsume];");
        }
    }
}
