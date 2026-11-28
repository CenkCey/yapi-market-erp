/*
  Yapi Market ERP - runtime database permissions, version 15 (ADR-057 P3 platform MFA tables; v14 ADR-057 P1 support and platform schemas; ERP-006a S3-B, ADR-042 D-4; v5 ERP-006b sales, v6 stock counts, ADR-048 D9; v7 replenishment requests, ADR-049 S1; v8 replenishment shipments, ADR-049 amendment 2; v9 replenishment receipts, ADR-049 amendment 3; v10 suppliers, ADR-050 S1; v11 procurement requests, purchase orders, goods receipts, ADR-050 S2; v12 audit log, ADR-055; v13 user role administration, ADR-055 S2).

  PURPOSE  The application connects with a least-privilege SQL user: no db_owner, no DDL, and the append-only stock ledger
           (StockMovements) is SELECT + INSERT only. Migrations run under a DIFFERENT, privileged login (deployment, not part of S3).
  STATUS   Repository artifact. NOT applied to any database by S3. Applying it to a real database is a deployment step that needs
           the operator's explicit decision (take a backup first; the script changes permissions only, it never touches data).
  USAGE    (v14: -v PlatformUser="<db user>" is REQUIRED by sqlcmd (an undefined variable stops it); pass -v PlatformUser=NONE to add no member (sqlcmd cannot pass an empty value). The role YapiMarketPlatform is always created)
           1) Apply all EF migrations first (tables, sequence and __EFMigrationsHistory must exist).
           2) Create the runtime user yourself, for example:  CREATE USER [YapiMarketApp] FOR LOGIN [YapiMarketApp];
           3) sqlcmd -d <database> -v RuntimeUser="YapiMarketApp" -i ops/db/001_runtime_grants.sql
           The script is idempotent: running it again changes nothing. It refuses to run when the user is a member of a privileged
           fixed role (db_owner, db_ddladmin, db_datawriter, db_securityadmin, db_accessadmin); remove the membership yourself.
  VERIFY   The application checks at startup (StartupIntegrityCheck): trigger enabled, principal not db_owner/sysadmin, no UPDATE/DELETE/ALTER
           on StockMovements. Fatal outside Development.
  ROLLBACK ALTER ROLE [YapiMarketRuntime] DROP MEMBER [<user>];  then DROP ROLE [YapiMarketRuntime];  (permissions disappear with the role;
           v14 adds: DROP ROLE [YapiMarketPlatform] after removing its members (the migration itself is rolled back with the EF Down or a backup restore).
           the DENY entries are removed with it). Nothing else is changed.
  LIMIT    db_owner / sysadmin sessions (migration login, DBAs) can still TRUNCATE or DROP: accepted, covered by backups (ADR-042 D-4).
  Adding a table: extend the grants below and the Infrastructure test StockRuntimeGrantsLocalDbTests, then bump the version.
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @RuntimeUser sysname = N'$(RuntimeUser)';
DECLARE @Version int = 15;
DECLARE @sql nvarchar(max);
DECLARE @PlatformUser sysname = NULLIF(N'$(PlatformUser)', N'NONE'); -- optional: sqlcmd -v PlatformUser="..." or NONE (v14)
IF CHARINDEX(NCHAR(36) + N'(', @PlatformUser) > 0 SET @PlatformUser = NULL; -- variable not passed: no membership change

IF @RuntimeUser IS NULL OR LEN(@RuntimeUser) = 0 OR CHARINDEX(NCHAR(36) + N'(', @RuntimeUser) > 0
    THROW 50001, N'Pass the runtime database user: sqlcmd -v RuntimeUser="<user>".', 1;
IF DATABASE_PRINCIPAL_ID(@RuntimeUser) IS NULL
    THROW 50002, N'The runtime database user does not exist; create it first (CREATE USER ... FOR LOGIN ...).', 1;
IF IS_ROLEMEMBER(N'db_owner', @RuntimeUser) = 1 OR IS_ROLEMEMBER(N'db_ddladmin', @RuntimeUser) = 1
   OR IS_ROLEMEMBER(N'db_datawriter', @RuntimeUser) = 1 OR IS_ROLEMEMBER(N'db_securityadmin', @RuntimeUser) = 1
   OR IS_ROLEMEMBER(N'db_accessadmin', @RuntimeUser) = 1
    THROW 50003, N'The runtime user is a member of a privileged fixed database role; remove it first (the runtime must not own the database).', 1;

BEGIN TRANSACTION;

IF DATABASE_PRINCIPAL_ID(N'YapiMarketRuntime') IS NULL
    CREATE ROLE [YapiMarketRuntime];

-- Reference data and metadata.
GRANT SELECT ON OBJECT::[dbo].[StockLocations]         TO [YapiMarketRuntime];
GRANT SELECT ON OBJECT::[dbo].[Roles]                  TO [YapiMarketRuntime];
GRANT SELECT, INSERT, DELETE ON OBJECT::[dbo].[UserRoles] TO [YapiMarketRuntime]; -- v13 (ADR-055 S2): replaceUserRoles inserts and deletes role links
GRANT SELECT ON OBJECT::[dbo].[__EFMigrationsHistory]  TO [YapiMarketRuntime]; -- pending-migration check

-- Catalog (no hard deletes: variants are deactivated, ADR-014).
GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[Units]           TO [YapiMarketRuntime];
GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[Brands]          TO [YapiMarketRuntime];
GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[Categories]      TO [YapiMarketRuntime];
GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[ProductFamilies] TO [YapiMarketRuntime];
GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[AttributeDefinitions] TO [YapiMarketRuntime]; -- v2 (ADR-047 S2)
GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[AttributeOptions]     TO [YapiMarketRuntime]; -- v2: option list replace deletes unused options
GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[ProductVariants] TO [YapiMarketRuntime];
GRANT SELECT, INSERT, DELETE ON OBJECT::[dbo].[VariantAttributeValues] TO [YapiMarketRuntime]; -- v3 (ADR-047 S3): a variant's value set is replaced
GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[Shelves]                 TO [YapiMarketRuntime]; -- v4 (ADR-047 S4): shelves are deactivated, never deleted
GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[VariantShelfAssignments] TO [YapiMarketRuntime]; -- v4: assignments are closed (UPDATE EndedAt), never deleted
GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[Suppliers]               TO [YapiMarketRuntime]; -- v10 (ADR-050 S1): suppliers are deactivated, never deleted
GRANT SELECT, INSERT, DELETE ON OBJECT::[dbo].[VariantSuppliers]         TO [YapiMarketRuntime]; -- v10: a variant's supplier list is replaced
GRANT UPDATE ON OBJECT::[dbo].[VariantIdSequence]               TO [YapiMarketRuntime]; -- NEXT VALUE FOR needs UPDATE on the sequence

-- Identity and sessions.
GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[Users]         TO [YapiMarketRuntime];
GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[AuthSessions]  TO [YapiMarketRuntime];
GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[RefreshTokens] TO [YapiMarketRuntime];

-- Stock core.
GRANT SELECT, INSERT, UPDATE         ON OBJECT::[dbo].[OpeningBalances]     TO [YapiMarketRuntime];
GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[OpeningBalanceLines] TO [YapiMarketRuntime]; -- DRAFT line replacement
GRANT SELECT, INSERT, UPDATE         ON OBJECT::[dbo].[Sales]               TO [YapiMarketRuntime]; -- v5 (ADR-048 D9): header UPDATE only on cancel, never deleted
GRANT SELECT, INSERT                 ON OBJECT::[dbo].[SaleLines]           TO [YapiMarketRuntime]; -- v5: lines are immutable
GRANT SELECT, INSERT, UPDATE         ON OBJECT::[dbo].[StockCounts]         TO [YapiMarketRuntime]; -- v6 (ADR-048 D9): header UPDATE on approve/reject/cancel, never deleted
GRANT SELECT, INSERT, UPDATE         ON OBJECT::[dbo].[StockCountLines]     TO [YapiMarketRuntime]; -- v6: only IsOpen changes (set to 0 on close); never deleted
GRANT SELECT, INSERT, UPDATE         ON OBJECT::[dbo].[ReplenishmentRequests] TO [YapiMarketRuntime]; -- v7 (ADR-049 S1): quantity edit, cancel (and later states); never deleted
GRANT SELECT, INSERT                 ON OBJECT::[dbo].[ReplenishmentEvents]   TO [YapiMarketRuntime]; -- v7: append-only
GRANT SELECT, INSERT                 ON OBJECT::[dbo].[ReplenishmentShipments] TO [YapiMarketRuntime]; -- v8 (ADR-049 amendment 2); v9 adds column-level UPDATE below
GRANT SELECT, INSERT, UPDATE         ON OBJECT::[dbo].[ProcurementRequests]   TO [YapiMarketRuntime]; -- v11 (ADR-050 S2): edit quantity/supplier, approve, reject; never deleted
GRANT SELECT, INSERT                 ON OBJECT::[dbo].[ProcurementEvents]     TO [YapiMarketRuntime]; -- v11: append-only
GRANT SELECT, INSERT, UPDATE         ON OBJECT::[dbo].[PurchaseOrders]        TO [YapiMarketRuntime]; -- v11: status and close columns; never deleted
GRANT SELECT, INSERT, UPDATE         ON OBJECT::[dbo].[PurchaseOrderLines]    TO [YapiMarketRuntime]; -- v11: Received/Closed quantities move; never deleted
GRANT SELECT, INSERT                 ON OBJECT::[dbo].[GoodsReceipts]         TO [YapiMarketRuntime]; -- v11: append-only
GRANT SELECT, INSERT                 ON OBJECT::[dbo].[GoodsReceiptLines]     TO [YapiMarketRuntime]; -- v11: append-only
GRANT SELECT, INSERT                 ON OBJECT::[dbo].[AuditEvents]           TO [YapiMarketRuntime]; -- v12 (ADR-055): append-only
GRANT SELECT, INSERT                 ON OBJECT::[dbo].[IdempotencyRecords]  TO [YapiMarketRuntime];
GRANT SELECT, INSERT, UPDATE         ON OBJECT::[dbo].[StockBalances]       TO [YapiMarketRuntime]; -- UPDATE only by the ledger (single write path)
GRANT SELECT, INSERT                 ON OBJECT::[dbo].[StockMovements]      TO [YapiMarketRuntime]; -- append-only
GRANT VIEW DEFINITION                ON OBJECT::[dbo].[StockMovements]      TO [YapiMarketRuntime]; -- lets the startup check see the trigger

-- Hard stops (DENY wins over any other grant). ALTER on a table covers TRUNCATE, DISABLE TRIGGER and DROP of the object's parts.
DENY UPDATE, DELETE, ALTER ON OBJECT::[dbo].[StockMovements] TO [YapiMarketRuntime];
DENY UPDATE, DELETE, ALTER ON OBJECT::[dbo].[ReplenishmentEvents] TO [YapiMarketRuntime]; -- v7
DENY UPDATE, DELETE, ALTER ON OBJECT::[dbo].[ProcurementEvents] TO [YapiMarketRuntime]; -- v11
DENY UPDATE, DELETE, ALTER ON OBJECT::[dbo].[GoodsReceipts] TO [YapiMarketRuntime]; -- v11
DENY UPDATE, DELETE, ALTER ON OBJECT::[dbo].[GoodsReceiptLines] TO [YapiMarketRuntime]; -- v11
DENY UPDATE, DELETE, ALTER ON OBJECT::[dbo].[AuditEvents] TO [YapiMarketRuntime]; -- v12
DENY DELETE, ALTER ON OBJECT::[dbo].[ProcurementRequests] TO [YapiMarketRuntime]; -- v11
DENY DELETE, ALTER ON OBJECT::[dbo].[PurchaseOrders] TO [YapiMarketRuntime]; -- v11
DENY DELETE, ALTER ON OBJECT::[dbo].[PurchaseOrderLines] TO [YapiMarketRuntime]; -- v11
-- v9 (ADR-049 amendment 3): shipments move forward (receive, resolve). v8 granted only SELECT, INSERT. Any table-level UPDATE grant or DENY would override a column GRANT, so it is revoked first (idempotent: a no-op
-- when absent), then UPDATE is granted on the receipt/resolution columns only; identity, quantity and shipping columns stay unwritable. DELETE and ALTER stay denied.
-- The forward-only trigger TR_ReplenishmentShipments_AppendOnly is the second layer.
REVOKE UPDATE ON OBJECT::[dbo].[ReplenishmentShipments] FROM [YapiMarketRuntime];
GRANT UPDATE ([Status], [ReceivedQuantity], [DiscrepancyQuantity], [ReceivedAt], [ReceivedByUserId], [Resolution], [ResolutionReason], [ResolvedAt], [ResolvedByUserId]) ON OBJECT::[dbo].[ReplenishmentShipments] TO [YapiMarketRuntime];
DENY DELETE, ALTER ON OBJECT::[dbo].[ReplenishmentShipments] TO [YapiMarketRuntime];
DENY DELETE, ALTER                     ON OBJECT::[dbo].[StockBalances]  TO [YapiMarketRuntime];
DENY ALTER ON SCHEMA::[dbo] TO [YapiMarketRuntime]; -- no CREATE/ALTER/DROP/TRUNCATE of any dbo object

-- v14 (ADR-057 P1): support schema for the company runtime. Requests move through the state machine (UPDATE), messages and events are append-only. The company runtime can never touch schema platform.
GRANT SELECT, INSERT ON OBJECT::[support].[SupportRequests] TO [YapiMarketRuntime];
REVOKE UPDATE ON OBJECT::[support].[SupportRequests] FROM [YapiMarketRuntime]; -- table-level UPDATE would override the column list
GRANT UPDATE ([Status], [Priority], [Version], [UpdatedAt], [LastTraceId]) ON OBJECT::[support].[SupportRequests] TO [YapiMarketRuntime]; -- transitions only; identity, requester, title and context columns are immutable
GRANT SELECT, INSERT         ON OBJECT::[support].[SupportMessages] TO [YapiMarketRuntime];
GRANT SELECT, INSERT         ON OBJECT::[support].[SupportEvents]   TO [YapiMarketRuntime];
DENY DELETE, ALTER           ON OBJECT::[support].[SupportRequests] TO [YapiMarketRuntime];
DENY UPDATE, DELETE, ALTER   ON OBJECT::[support].[SupportMessages] TO [YapiMarketRuntime];
DENY UPDATE, DELETE, ALTER   ON OBJECT::[support].[SupportEvents]   TO [YapiMarketRuntime];
DENY ALTER ON SCHEMA::[support] TO [YapiMarketRuntime];
DENY SELECT, INSERT, UPDATE, DELETE, EXECUTE, ALTER ON SCHEMA::[platform] TO [YapiMarketRuntime];

-- v14: role for the vendor admin host (principal YapiMarketPlatform, ADR-057). It reads support data only through the platform views (no company user ids) and, for the UPDATE ... WHERE of a transition,
-- the non-sensitive request columns (never RequesterUserId: error 230). Everything in dbo is denied (error 229). Messages and events: INSERT only (plus SELECT of Id for OUTPUT INSERTED).
IF DATABASE_PRINCIPAL_ID(N'YapiMarketPlatform') IS NULL
    CREATE ROLE [YapiMarketPlatform];

GRANT SELECT ON OBJECT::[platform].[SupportRequestsView] TO [YapiMarketPlatform];
GRANT SELECT ON OBJECT::[platform].[SupportMessagesView] TO [YapiMarketPlatform];
GRANT SELECT ON OBJECT::[platform].[SupportEventsView]   TO [YapiMarketPlatform];
GRANT SELECT, INSERT, UPDATE ON OBJECT::[platform].[PlatformUsers]    TO [YapiMarketPlatform];
GRANT SELECT, INSERT, UPDATE ON OBJECT::[platform].[PlatformSessions] TO [YapiMarketPlatform];
GRANT SELECT ([Id], [Number], [RequesterDisplayName], [RequesterRoles], [Category], [Priority], [Title], [Status], [Version], [CreatedAt], [UpdatedAt], [ClientChannel], [AppVersion], [Route], [LastTraceId]) ON OBJECT::[support].[SupportRequests] TO [YapiMarketPlatform];
GRANT UPDATE ([Status], [Priority], [Version], [UpdatedAt]) ON OBJECT::[support].[SupportRequests] TO [YapiMarketPlatform];
GRANT INSERT ON OBJECT::[support].[SupportMessages] TO [YapiMarketPlatform];
GRANT INSERT ON OBJECT::[support].[SupportEvents]   TO [YapiMarketPlatform]; -- table-level: covers FromPriority/ToPriority (ADR-057 priority event), no column list to change; runtime INSERT is table-level too; reads only via platform.SupportEventsView
GRANT SELECT ([Id]) ON OBJECT::[support].[SupportMessages] TO [YapiMarketPlatform];
GRANT SELECT ([Id]) ON OBJECT::[support].[SupportEvents]   TO [YapiMarketPlatform];
DENY DELETE, ALTER         ON OBJECT::[support].[SupportRequests] TO [YapiMarketPlatform];
DENY UPDATE, DELETE, ALTER ON OBJECT::[support].[SupportMessages] TO [YapiMarketPlatform];
DENY UPDATE, DELETE, ALTER ON OBJECT::[support].[SupportEvents]   TO [YapiMarketPlatform];
DENY DELETE, ALTER         ON OBJECT::[platform].[PlatformUsers]    TO [YapiMarketPlatform];
DENY DELETE, ALTER         ON OBJECT::[platform].[PlatformSessions] TO [YapiMarketPlatform];

-- v15 (ADR-057 P3 MFA): the new PlatformUsers columns are covered by the table-level grant above. Challenges are SELECT/INSERT/UPDATE(ConsumedAt, FailedAttempts) (no DELETE: rows accumulate, retention open).
-- Recovery codes: INSERT a batch, mark used (UPDATE of UsedAt only; the trigger TR_PlatformRecoveryCodes_UseOnce also allows only NULL to a value). Never DELETE or ALTER.
GRANT SELECT, INSERT ON OBJECT::[platform].[PlatformMfaChallenges] TO [YapiMarketPlatform];
REVOKE UPDATE ON OBJECT::[platform].[PlatformMfaChallenges] FROM [YapiMarketPlatform]; -- table-level UPDATE would override the column list
GRANT UPDATE ([ConsumedAt], [FailedAttempts]) ON OBJECT::[platform].[PlatformMfaChallenges] TO [YapiMarketPlatform]; -- a challenge can be consumed or counted, never un-consumed through other columns
GRANT SELECT, INSERT         ON OBJECT::[platform].[PlatformRecoveryCodes] TO [YapiMarketPlatform];
REVOKE UPDATE ON OBJECT::[platform].[PlatformRecoveryCodes] FROM [YapiMarketPlatform]; -- table-level UPDATE would override the column list
GRANT UPDATE ([UsedAt]) ON OBJECT::[platform].[PlatformRecoveryCodes] TO [YapiMarketPlatform];
DENY DELETE, ALTER ON OBJECT::[platform].[PlatformMfaChallenges] TO [YapiMarketPlatform];
DENY DELETE, ALTER ON OBJECT::[platform].[PlatformRecoveryCodes] TO [YapiMarketPlatform];
DENY ALTER ON SCHEMA::[support]  TO [YapiMarketPlatform];
DENY ALTER ON SCHEMA::[platform] TO [YapiMarketPlatform];
DENY SELECT, INSERT, UPDATE, DELETE, EXECUTE, ALTER ON SCHEMA::[dbo] TO [YapiMarketPlatform];

IF IS_ROLEMEMBER(N'YapiMarketPlatform', @RuntimeUser) = 1
    THROW 50006, N'The runtime user must not be a member of YapiMarketPlatform.', 1;
IF @PlatformUser IS NOT NULL
BEGIN
    IF DATABASE_PRINCIPAL_ID(@PlatformUser) IS NULL
        THROW 50004, N'The platform database user does not exist; create it first (CREATE USER ... FOR LOGIN ...).', 1;
    IF @PlatformUser = @RuntimeUser OR IS_ROLEMEMBER(N'db_ddladmin', @PlatformUser) = 1 OR IS_ROLEMEMBER(N'db_securityadmin', @PlatformUser) = 1 OR IS_ROLEMEMBER(N'db_accessadmin', @PlatformUser) = 1 OR IS_ROLEMEMBER(N'YapiMarketRuntime', @PlatformUser) = 1 OR IS_ROLEMEMBER(N'db_owner', @PlatformUser) = 1 OR IS_ROLEMEMBER(N'db_datareader', @PlatformUser) = 1 OR IS_ROLEMEMBER(N'db_datawriter', @PlatformUser) = 1
        THROW 50005, N'The platform user must not be the runtime user or a member of YapiMarketRuntime, db_owner, db_ddladmin, db_securityadmin, db_accessadmin, db_datareader or db_datawriter.', 1;
    IF IS_ROLEMEMBER(N'YapiMarketPlatform', @PlatformUser) = 0
    BEGIN
        SET @sql = N'ALTER ROLE [YapiMarketPlatform] ADD MEMBER ' + QUOTENAME(@PlatformUser) + N';';
        EXEC (@sql);
    END;
END;

IF IS_ROLEMEMBER(N'YapiMarketRuntime', @RuntimeUser) = 0
BEGIN
    SET @sql = N'ALTER ROLE [YapiMarketRuntime] ADD MEMBER ' + QUOTENAME(@RuntimeUser) + N';';
    EXEC (@sql);
END;

IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE [class] = 0 AND [name] = N'YapiMarket.RuntimeGrantsVersion')
    EXEC sys.sp_updateextendedproperty @name = N'YapiMarket.RuntimeGrantsVersion', @value = @Version;
ELSE
    EXEC sys.sp_addextendedproperty @name = N'YapiMarket.RuntimeGrantsVersion', @value = @Version;

COMMIT TRANSACTION;
PRINT N'Runtime grants version 15 applied for ' + @RuntimeUser + N'.';
