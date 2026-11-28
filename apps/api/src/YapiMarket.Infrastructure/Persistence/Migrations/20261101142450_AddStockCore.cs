using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStockCore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllowsFractionalQuantity",
                table: "Units",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "IdempotencyRecords",
                columns: table => new
                {
                    IdempotencyRecordId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Operation = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RequestHash = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: false),
                    ResponseStatusCode = table.Column<int>(type: "int", nullable: false),
                    ResponseContentType = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: true),
                    ResponseBody = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ResponseETag = table.Column<string>(type: "varchar(130)", unicode: false, maxLength: 130, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IdempotencyRecords", x => x.IdempotencyRecordId);
                    table.CheckConstraint("CK_IdempotencyRecords_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
                    table.CheckConstraint("CK_IdempotencyRecords_Key_Length", "LEN([IdempotencyKey]) BETWEEN 1 AND 128");
                    table.CheckConstraint("CK_IdempotencyRecords_ResponseStatusCode", "[ResponseStatusCode] BETWEEN 100 AND 599");
                    table.ForeignKey(
                        name: "FK_IdempotencyRecords_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OpeningBalances",
                columns: table => new
                {
                    OpeningBalanceId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Status = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PostedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PostedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CancelledByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CancelledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Revision = table.Column<int>(type: "int", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OpeningBalances", x => x.OpeningBalanceId);
                    table.CheckConstraint("CK_OpeningBalances_Revision_Positive", "[Revision] >= 1");
                    table.CheckConstraint("CK_OpeningBalances_Status", "[Status] IN ('DRAFT', 'POSTED', 'CANCELLED')");
                    table.CheckConstraint("CK_OpeningBalances_Status_Audit_Consistent", "([Status] = 'DRAFT' AND [PostedAt] IS NULL AND [PostedByUserId] IS NULL AND [CancelledAt] IS NULL AND [CancelledByUserId] IS NULL) OR ([Status] = 'POSTED' AND [PostedAt] IS NOT NULL AND [PostedByUserId] IS NOT NULL AND [CancelledAt] IS NULL AND [CancelledByUserId] IS NULL) OR ([Status] = 'CANCELLED' AND [CancelledAt] IS NOT NULL AND [CancelledByUserId] IS NOT NULL AND [PostedAt] IS NULL AND [PostedByUserId] IS NULL)");
                    table.ForeignKey(
                        name: "FK_OpeningBalances_Users_CancelledByUserId",
                        column: x => x.CancelledByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OpeningBalances_Users_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OpeningBalances_Users_PostedByUserId",
                        column: x => x.PostedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "StockLocations",
                columns: table => new
                {
                    LocationId = table.Column<byte>(type: "tinyint", nullable: false),
                    Code = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    Kind = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    HasBalance = table.Column<bool>(type: "bit", nullable: false),
                    CanHoldReserved = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockLocations", x => x.LocationId);
                    table.CheckConstraint("CK_StockLocations_Kind", "[Kind] IN ('Physical', 'VirtualWithBalance', 'VirtualWithoutBalance')");
                });

            migrationBuilder.CreateTable(
                name: "OpeningBalanceLines",
                columns: table => new
                {
                    LineId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    VariantId = table.Column<int>(type: "int", nullable: false),
                    LocationId = table.Column<byte>(type: "tinyint", nullable: false),
                    Quantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    OpeningBalanceId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OpeningBalanceLines", x => x.LineId);
                    table.CheckConstraint("CK_OpeningBalanceLines_Location", "[LocationId] IN (1, 2)");
                    table.CheckConstraint("CK_OpeningBalanceLines_Quantity_Positive", "[Quantity] > 0");
                    table.ForeignKey(
                        name: "FK_OpeningBalanceLines_OpeningBalances_OpeningBalanceId",
                        column: x => x.OpeningBalanceId,
                        principalTable: "OpeningBalances",
                        principalColumn: "OpeningBalanceId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_OpeningBalanceLines_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "ProductVariants",
                        principalColumn: "VariantId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OpeningBalanceLines_StockLocations_LocationId",
                        column: x => x.LocationId,
                        principalTable: "StockLocations",
                        principalColumn: "LocationId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "StockBalances",
                columns: table => new
                {
                    VariantId = table.Column<int>(type: "int", nullable: false),
                    LocationId = table.Column<byte>(type: "tinyint", nullable: false),
                    OnHand = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    Reserved = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockBalances", x => new { x.VariantId, x.LocationId });
                    table.CheckConstraint("CK_StockBalances_Location_HoldsBalance", "[LocationId] IN (1, 2, 3)");
                    table.CheckConstraint("CK_StockBalances_OnHand_NonNegative", "[OnHand] >= 0");
                    table.CheckConstraint("CK_StockBalances_Reserved_LessOrEqualOnHand", "[Reserved] <= [OnHand]");
                    table.CheckConstraint("CK_StockBalances_Reserved_NonNegative", "[Reserved] >= 0");
                    table.CheckConstraint("CK_StockBalances_Reserved_ZeroWhereNotAllowed", "[LocationId] NOT IN (1, 3) OR [Reserved] = 0");
                    table.ForeignKey(
                        name: "FK_StockBalances_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "ProductVariants",
                        principalColumn: "VariantId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StockBalances_StockLocations_LocationId",
                        column: x => x.LocationId,
                        principalTable: "StockLocations",
                        principalColumn: "LocationId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "StockMovements",
                columns: table => new
                {
                    MovementId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    MovementType = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    VariantId = table.Column<int>(type: "int", nullable: false),
                    FromLocationId = table.Column<byte>(type: "tinyint", nullable: false),
                    ToLocationId = table.Column<byte>(type: "tinyint", nullable: false),
                    Quantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    ReversalOfMovementId = table.Column<long>(type: "bigint", nullable: true),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ReferenceId = table.Column<long>(type: "bigint", nullable: false),
                    ReferenceLineId = table.Column<long>(type: "bigint", nullable: true),
                    ReferenceType = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockMovements", x => x.MovementId);
                    table.CheckConstraint("CK_StockMovements_From_To_Differ", "[FromLocationId] <> [ToLocationId]");
                    table.CheckConstraint("CK_StockMovements_MovementType", "[MovementType] IN ('OPENING')");
                    table.CheckConstraint("CK_StockMovements_OccurredAt_Utc", "DATEPART(TZoffset, [OccurredAt]) = 0");
                    table.CheckConstraint("CK_StockMovements_Opening_Shape", "[MovementType] <> 'OPENING' OR ([FromLocationId] = 4 AND [ToLocationId] IN (1, 2) AND [ReferenceLineId] IS NOT NULL AND [ReversalOfMovementId] IS NULL)");
                    table.CheckConstraint("CK_StockMovements_Quantity_Positive", "[Quantity] > 0");
                    table.CheckConstraint("CK_StockMovements_ReferenceId_Positive", "[ReferenceId] >= 1");
                    table.CheckConstraint("CK_StockMovements_ReferenceType", "[ReferenceType] IN ('OPENING_BALANCE')");
                    table.ForeignKey(
                        name: "FK_StockMovements_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "ProductVariants",
                        principalColumn: "VariantId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StockMovements_StockLocations_FromLocationId",
                        column: x => x.FromLocationId,
                        principalTable: "StockLocations",
                        principalColumn: "LocationId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StockMovements_StockLocations_ToLocationId",
                        column: x => x.ToLocationId,
                        principalTable: "StockLocations",
                        principalColumn: "LocationId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StockMovements_StockMovements_ReversalOfMovementId",
                        column: x => x.ReversalOfMovementId,
                        principalTable: "StockMovements",
                        principalColumn: "MovementId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StockMovements_Users_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "StockLocations",
                columns: new[] { "LocationId", "CanHoldReserved", "HasBalance", "Kind", "Code" },
                values: new object[,]
                {
                    { (byte)1, false, true, "Physical", "SHELF_AREA" },
                    { (byte)2, true, true, "Physical", "WAREHOUSE" },
                    { (byte)3, false, true, "VirtualWithBalance", "TRANSIT" },
                    { (byte)4, false, false, "VirtualWithoutBalance", "EXTERNAL_OPENING" },
                    { (byte)5, false, false, "VirtualWithoutBalance", "SUPPLIER" },
                    { (byte)6, false, false, "VirtualWithoutBalance", "CUSTOMER" },
                    { (byte)7, false, false, "VirtualWithoutBalance", "LOSS" },
                    { (byte)8, false, false, "VirtualWithoutBalance", "ADJUSTMENT" }
                });

            migrationBuilder.CreateIndex(
                name: "IX_IdempotencyRecords_CreatedAt",
                table: "IdempotencyRecords",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "UX_IdempotencyRecords_User_Operation_Key",
                table: "IdempotencyRecords",
                columns: new[] { "UserId", "Operation", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OpeningBalanceLines_LocationId",
                table: "OpeningBalanceLines",
                column: "LocationId");

            migrationBuilder.CreateIndex(
                name: "IX_OpeningBalanceLines_VariantId",
                table: "OpeningBalanceLines",
                column: "VariantId");

            migrationBuilder.CreateIndex(
                name: "UX_OpeningBalanceLines_Document_Variant_Location",
                table: "OpeningBalanceLines",
                columns: new[] { "OpeningBalanceId", "VariantId", "LocationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OpeningBalances_CancelledByUserId",
                table: "OpeningBalances",
                column: "CancelledByUserId",
                filter: "[CancelledByUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OpeningBalances_CreatedAt_OpeningBalanceId",
                table: "OpeningBalances",
                columns: new[] { "CreatedAt", "OpeningBalanceId" });

            migrationBuilder.CreateIndex(
                name: "IX_OpeningBalances_CreatedByUserId",
                table: "OpeningBalances",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_OpeningBalances_PostedByUserId",
                table: "OpeningBalances",
                column: "PostedByUserId",
                filter: "[PostedByUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OpeningBalances_Status_CreatedAt",
                table: "OpeningBalances",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_StockBalances_LocationId",
                table: "StockBalances",
                column: "LocationId");

            migrationBuilder.CreateIndex(
                name: "UX_StockLocations_Code",
                table: "StockLocations",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_CreatedByUserId",
                table: "StockMovements",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_FromLocationId_MovementId",
                table: "StockMovements",
                columns: new[] { "FromLocationId", "MovementId" });

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_ReversalOfMovementId",
                table: "StockMovements",
                column: "ReversalOfMovementId",
                filter: "[ReversalOfMovementId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_ToLocationId_MovementId",
                table: "StockMovements",
                columns: new[] { "ToLocationId", "MovementId" });

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_VariantId_MovementId",
                table: "StockMovements",
                columns: new[] { "VariantId", "MovementId" });

            migrationBuilder.CreateIndex(
                name: "UX_StockMovements_Opening",
                table: "StockMovements",
                columns: new[] { "VariantId", "ToLocationId" },
                unique: true,
                filter: "[MovementType] = 'OPENING'");

            // Hand-written part (ADR-039 D4/D5). Both statements are exposed as constants so tests can inspect/re-run them.
            migrationBuilder.Sql(AppendOnlyTriggerSql);
            migrationBuilder.Sql(BackfillBalancesSql);
        }

        /// <summary>
        /// ADR-039 D5: the ledger is append-only. The trigger rejects every UPDATE and DELETE (also from db_owner sessions that did not
        /// disable it). TRUNCATE TABLE does not fire DML triggers; at deployment additionally DENY UPDATE/DELETE/ALTER to the application
        /// login (ADR-039 D5, deployment step, not a migration).
        /// </summary>
        public const string AppendOnlyTriggerBody =
            "CREATE TRIGGER [dbo].[TR_StockMovements_AppendOnly] ON [dbo].[StockMovements]\n" +
            "AFTER UPDATE, DELETE\n" +
            "AS\n" +
            "BEGIN\n" +
            "    SET NOCOUNT ON;\n" +
            "    THROW 50901, N'StockMovements is append-only: UPDATE and DELETE are rejected (ADR-039 D5).', 1;\n" +
            "END";

        /// <summary>
        /// The trigger body wrapped in EXEC so it is a legal statement inside the IF NOT EXISTS blocks of an idempotent script
        /// (CREATE TRIGGER must otherwise be the first statement of its batch).
        /// </summary>
        public static readonly string AppendOnlyTriggerSql = "EXEC(N'" + AppendOnlyTriggerBody.Replace("'", "''") + "')";

        /// <summary>
        /// ADR-039 D4: every existing variant gets one zero balance row per balance-holding location (SHELF_AREA, WAREHOUSE, TRANSIT).
        /// Idempotent (NOT EXISTS) and derived from the seeded StockLocations rows; no stock is invented (OnHand = Reserved = 0).
        /// </summary>
        public const string BackfillBalancesSql =
            "INSERT INTO [dbo].[StockBalances] ([VariantId], [LocationId], [OnHand], [Reserved])\n" +
            "SELECT v.[VariantId], l.[LocationId], 0, 0\n" +
            "FROM [dbo].[ProductVariants] AS v\n" +
            "CROSS JOIN [dbo].[StockLocations] AS l\n" +
            "WHERE l.[HasBalance] = 1\n" +
            "  AND NOT EXISTS (SELECT 1 FROM [dbo].[StockBalances] AS b WHERE b.[VariantId] = v.[VariantId] AND b.[LocationId] = l.[LocationId]);";

        /// <summary>
        /// Down guard (ADR-039): sets @stockDataExists when stock data exists and THROWs 50902.
        /// Stock data = any row in StockMovements, OpeningBalances, OpeningBalanceLines or IdempotencyRecords, or any StockBalances row with
        /// OnHand &lt;&gt; 0 or Reserved &lt;&gt; 0. The zero balance rows written by the Up backfill and the seeded StockLocations rows
        /// are not data and do not block. Units.AllowsFractionalQuantity flags are admin data that Down loses by design (not checked).
        /// The reads take TABLOCKX + HOLDLOCK. Inside EF's migration transaction (or the script's BEGIN TRANSACTION) the locks last until
        /// that transaction ends, so no writer can commit between the guard and the DROPs (also under READ_COMMITTED_SNAPSHOT); on an empty
        /// table the lock still protects the empty range. Outside a transaction the locks would end with each statement (not a supported way to run Down).
        /// All tables are read before the decision so every table is locked. The tables exist at this point of Down.
        /// </summary>
        public const string DownGuardSql =
            "DECLARE @stockDataExists bit = 0;\n" +
            "IF EXISTS (SELECT 1 FROM [dbo].[StockMovements] WITH (TABLOCKX, HOLDLOCK)) SET @stockDataExists = 1;\n" +
            "IF EXISTS (SELECT 1 FROM [dbo].[OpeningBalances] WITH (TABLOCKX, HOLDLOCK)) SET @stockDataExists = 1;\n" +
            "IF EXISTS (SELECT 1 FROM [dbo].[OpeningBalanceLines] WITH (TABLOCKX, HOLDLOCK)) SET @stockDataExists = 1;\n" +
            "IF EXISTS (SELECT 1 FROM [dbo].[IdempotencyRecords] WITH (TABLOCKX, HOLDLOCK)) SET @stockDataExists = 1;\n" +
            "IF EXISTS (SELECT 1 FROM [dbo].[StockBalances] WITH (TABLOCKX, HOLDLOCK) WHERE [OnHand] <> 0 OR [Reserved] <> 0) SET @stockDataExists = 1;\n" +
            "IF @stockDataExists = 1\n" +
            "BEGIN\n" +
            "    THROW 50902, N'Refusing to roll back AddStockCore: stock data exists (movements, opening-balance documents, idempotency records or non-zero balances). " +
            "Down would destroy the append-only ledger (ADR-039: preserve stock movements). Restore a backup or write a reviewed data migration instead.', 1;\n" +
            "END;\n";

        /// <summary>
        /// The destructive part, executed only in the SAME batch after <see cref="DownGuardSql"/> (FK-safe order). The default constraint of
        /// Units.AllowsFractionalQuantity has a system-generated name, so it is looked up and dropped dynamically before the column.
        /// </summary>
        public const string DownDropSql =
            "IF OBJECT_ID(N'[dbo].[TR_StockMovements_AppendOnly]', N'TR') IS NOT NULL DROP TRIGGER [dbo].[TR_StockMovements_AppendOnly];\n" +
            "DROP TABLE [dbo].[IdempotencyRecords];\n" +
            "DROP TABLE [dbo].[OpeningBalanceLines];\n" +
            "DROP TABLE [dbo].[StockBalances];\n" +
            "DROP TABLE [dbo].[StockMovements];\n" +
            "DROP TABLE [dbo].[OpeningBalances];\n" +
            "DROP TABLE [dbo].[StockLocations];\n" +
            "DECLARE @unitsFractionalDefault sysname = (SELECT dc.[name] FROM sys.default_constraints AS dc " +
            "JOIN sys.columns AS c ON c.[default_object_id] = dc.[object_id] " +
            "WHERE c.[object_id] = OBJECT_ID(N'[dbo].[Units]') AND c.[name] = N'AllowsFractionalQuantity');\n" +
            "DECLARE @dropUnitsDefault nvarchar(400) = N'ALTER TABLE [dbo].[Units] DROP CONSTRAINT ' + QUOTENAME(@unitsFractionalDefault);\n" +
            "IF @unitsFractionalDefault IS NOT NULL EXEC(@dropUnitsDefault);\n" +
            "ALTER TABLE [dbo].[Units] DROP COLUMN [AllowsFractionalQuantity];";

        /// <summary>The complete Down: guard first, then every destructive statement, as ONE batch.</summary>
        public const string DownSql = DownGuardSql + DownDropSql;

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back DESTROYS the stock tables and the Units.AllowsFractionalQuantity flags (admin data, lost by design, not guarded).
            // Guard AND all drops are ONE migrationBuilder.Sql batch (nothing destructive may live in another batch): THROW 50902 aborts the
            // whole batch, so no DROP runs - even in a runner that continues after errors (SSMS / sqlcmd without -b, XACT_ABORT OFF).
            // Inside EF's migration transaction the THROW makes EF roll back and the __EFMigrationsHistory row stays.
            // After a REFUSED Down in a generated script (normal and idempotent, verified by a test): EF emits guard, drops, the history
            // DELETE and the COMMIT as ONE batch (the only GO follows the COMMIT), so the THROW also skips the history DELETE and the COMMIT.
            // Nothing is changed and the history row stays; the script's BEGIN TRANSACTION stays OPEN (holding the guard's table locks)
            // until the session ends or the operator rolls it back. Operators should still prefer 'dotnet ef database update <previous
            // migration>' (EF rolls back by itself) or run scripts with 'sqlcmd -b' / ':on error exit'.
            migrationBuilder.Sql(DownSql);
        }
    }
}
