import type {
  AttributeDefinition,
  BrandDetail,
  BrandListItem,
  BrandRequest,
  ChangeProcurementQuantityRequest,
  ClosePurchaseOrderRequest,
  CreateGoodsReceiptRequest,
  SetPurchaseOrderShipmentRequest,
  GoodsReceiptLineInput,
  CreatePurchaseOrderRequest,
  PurchaseOrder,
  PurchaseOrderId,
  PurchaseOrderLineInput,
  PurchaseOrderPage,
  DashboardSummary,
  PurchaseOrdersQuery,
  ChangeProcurementSupplierRequest,
  ProcurementRequest,
  ProcurementRequestId,
  ProcurementRequestPage,
  ProcurementRequestsQuery,
  RejectProcurementRequestRequest,
  ListSuppliersQuery,
  ReplaceVariantSuppliersRequest,
  Supplier,
  SupplierPage,
  SupplierRequest,
  VariantSupplierList,
  CategoryDetail,
  CategoryListItem,
  CategoryRequest,
  CreateAttributeDefinitionRequest,
  CreateOpeningBalanceRequest,
  CreateVariantRequest,
  EntityId,
  CurrentUser,
  ListOptionsQuery,
  ListShelvesQuery,
  ListVariantsQuery,
  LoginRequest,
  OpeningBalance,
  OpeningBalanceId,
  OpeningBalanceLineInput,
  OpeningBalancePage,
  OpeningBalancesQuery,
  CancelSaleRequest,
  CancelReplenishmentRequestRequest,
  CreateReplenishmentShipmentRequest,
  ReceiveReplenishmentShipmentRequest,
  ResolveReplenishmentShipmentRequest,
  CancelReplenishmentRemainderRequest,
  ReplenishmentShipmentDetail,
  ReplenishmentShipmentId,
  ReplenishmentShipmentPage,
  ReplenishmentShipmentResolution,
  ReplenishmentShipmentsQuery,
  HoldReplenishmentRequestRequest,
  ChangeReplenishmentQuantityRequest,
  ReplenishmentRequest,
  ReplenishmentRequestId,
  ReplenishmentRequestPage,
  ReplenishmentRequestsQuery,
  CreateStockCountRequest,
  StockCount,
  StockCountId,
  StockCountLineInput,
  StockCountPage,
  StockCountsQuery,
  CreateSaleRequest,
  Sale,
  SaleId,
  SaleLineInput,
  SalePage,
  SalesQuery,
  SalesByGroupQuery,
  SalesByGroupReport,
  SalesSummaryQuery,
  SalesSummaryReport,
  ShelfCoverPage,
  ShelfCoverQuery,
  AddSupportMessageRequest,
  CreateSupportRequestRequest,
  SupportActionPage,
  SupportActionsQuery,
  SupportRequestDetail,
  SupportRequestPage,
  SupportRequestsQuery,
  TopVariantsQuery,
  TopVariantsReport,
  ReplaceAttributeOptionsRequest,
  ReplaceVariantAttributesRequest,
  Shelf,
  ShelfAssignmentList,
  ShelfAssignmentRequest,
  ShelfPage,
  ShelfRequest,
  StockPolicyRequest,
  Page,
  ProductFamilyDetail,
  ProductFamilyRequest,
  ProblemDetails,
  ProductVariantDetail,
  ProductVariantPage,
  StockBalancePage,
  StockBalancesQuery,
  StockMovementPage,
  StockMovementsQuery,
  AuditEventPage,
  AuditEventsQuery,
  ChangeOwnPasswordRequest,
  CreateUserRequest,
  ReplaceUserRolesRequest,
  UpdateUserRequest,
  UserDetail,
  UserPage,
  UsersQuery,
  TokenRequest,
  TokenResponse,
  UnitListItem,
  UpdateAttributeDefinitionRequest,
  UpdateVariantRequest,
  VariantCatalogDetail,
  VariantId,
} from './contract-types';
import { ApiError, InvalidResponseError, NetworkError } from './errors';

/** Tokens of the mobile bearer channel (ADR-038 D4/D5). Stored by the app in the platform secure store, never logged. */
export interface StoredTokens {
  accessToken: string;
  accessTokenExpiresAt: string;
  refreshToken: string;
  refreshTokenExpiresAt: string;
}

export interface TokenStore {
  load(): Promise<StoredTokens | null>;
  save(tokens: StoredTokens | null): Promise<void>;
}

export interface ApiClientOptions {
  /** '' for the same-origin web app (Angular proxy in development); the configured HTTPS base URL for mobile. Never hard-coded here. */
  baseUrl: string;
  fetch?: typeof fetch;
  /** Web: 'same-origin' (default). Mobile: 'omit' (bearer tokens are explicit, never ambient). */
  credentials?: RequestCredentials;
  /** Web cookie channel: returns the current value of the script-readable `__Host-XSRF-TOKEN` cookie. */
  readCsrfToken?: () => string | undefined;
  /** Mobile bearer channel. When set, authenticated operations send `Authorization: Bearer` and refresh single-flight. */
  tokenStore?: TokenStore;
  /** Called after the session is definitely gone (refresh token rejected). */
  onSessionExpired?: () => void;
  now?: () => number;
  /** Per-request timeout in milliseconds (default 30000; 0 disables). A timeout surfaces as NetworkError with timedOut = true. */
  timeoutMs?: number;
}

/** A document with its concurrency token: the `ETag` response header, sent back unchanged as `If-Match` (ADR-040 D7). */
export interface Versioned<T> {
  value: T;
  etag: string;
}

/** The result of createOpeningBalance: the new draft, its ETag and the `Location` header (null when the server sent none). */
/** The result of createStockCount: the SUBMITTED count, its ETag and the `Location` header (null when the server sent none). */
export interface CreatedStockCount extends Versioned<StockCount> {
  location: string | null;
}

/** The result of createSale: the completed sale, its ETag and the `Location` header (null when the server sent none). */
export interface CreatedSale extends Versioned<Sale> {
  location: string | null;
}

export interface CreatedOpeningBalance extends Versioned<OpeningBalance> {
  location: string | null;
}

/** A fresh key for a stock-affecting POST (1..128 visible ASCII characters). Generate once per user action and reuse it for retries. */
export function newIdempotencyKey(): string {
  return crypto.randomUUID();
}

type Query = Record<string, string | number | boolean | readonly (string | number | boolean)[] | undefined>;

interface CallOptions {
  query?: Query;
  body?: unknown;
  /** Needs the antiforgery header (cookie channel unsafe requests and web login). */
  csrf?: boolean;
  /** Authenticated operation: bearer when a token store is configured. */
  authenticated?: boolean;
  /** Request headers of the operation itself (`If-Match`, `Idempotency-Key`). */
  extraHeaders?: Record<string, string>;
  /** Called with the successful response before its body is read (to capture `ETag` / `Location`). */
  onResponse?: (response: Response) => void;
}

const MAX_DOCUMENT_ID = Number.MAX_SAFE_INTEGER;

const ACCESS_TOKEN_SKEW_MS = 30_000;
const DEFAULT_TIMEOUT_MS = 30_000;

export class ApiClient {
  private readonly fetchFn: typeof fetch;
  private readonly now: () => number;
  private refreshInFlight: Promise<StoredTokens> | null = null;
  private signingOut = false;

  constructor(private readonly options: ApiClientOptions) {
    this.fetchFn = options.fetch ?? ((input, init) => fetch(input, init));
    this.now = options.now ?? (() => Date.now());
  }

  // ---- Auth: web (cookie) -------------------------------------------------------------------

  /** Sets the antiforgery cookie pair. Call before login and after a 403 CSRF_TOKEN_INVALID. */
  async getCsrfToken(): Promise<void> {
    await this.rawRequest('GET', '/api/v1/auth/csrf');
  }

  async login(request: LoginRequest): Promise<CurrentUser> {
    await this.getCsrfToken();
    return this.call<CurrentUser>('POST', '/api/v1/auth/login', { body: request, csrf: true });
  }

  /** A 401 means the caller is already signed out and is treated as success (contract). */
  async logout(): Promise<void> {
    try {
      await this.call<void>('POST', '/api/v1/auth/logout', { csrf: true });
    } catch (error) {
      if (!(error instanceof ApiError && error.status === 401)) {
        throw error;
      }
    }
  }

  // ---- Auth: mobile (bearer) ----------------------------------------------------------------

  /** Issues tokens and persists both in the token store. */
  async signIn(request: TokenRequest): Promise<CurrentUser> {
    const store = this.requireTokenStore();
    const response = await this.rawRequest<TokenResponse>('POST', '/api/v1/auth/token', { body: request });
    await store.save(toStoredTokens(response));
    return response.user;
  }

  /** Revokes the session server-side (never 401) and clears the local tokens even when the network call fails. */
  async signOut(): Promise<void> {
    const store = this.requireTokenStore();
    this.signingOut = true; // ADR-052: no refresh may start, and none may finish, after logout begins
    await this.refreshInFlight?.catch(() => undefined);
    const tokens = await store.load();
    try {
      if (tokens) {
        await this.rawRequest('POST', '/api/v1/auth/token/revoke', { body: { refreshToken: tokens.refreshToken } });
      }
    } finally {
      await store.save(null);
      this.signingOut = false;
    }
  }

  /** True when a token store holds tokens. Validity is only known from the server (call getCurrentUser). */
  async hasStoredSession(): Promise<boolean> {
    return (await this.options.tokenStore?.load()) != null;
  }

  // ---- Current user -------------------------------------------------------------------------

  getCurrentUser(): Promise<CurrentUser> {
    return this.call<CurrentUser>('GET', '/api/v1/auth/me', { authenticated: true });
  }

  // ---- Catalog (permission Catalog.Read) ----------------------------------------------------

  getVariant(variantId: VariantId): Promise<ProductVariantDetail> {
    if (!Number.isInteger(variantId) || variantId < 1 || variantId > 2147483647) {
      throw new RangeError('variantId must be an integer in 1..2147483647');
    }
    return this.call<ProductVariantDetail>('GET', `/api/v1/variants/${variantId}`, { authenticated: true });
  }

  listVariants(query: ListVariantsQuery = {}): Promise<ProductVariantPage> {
    return this.call<ProductVariantPage>('GET', '/api/v1/variants', { authenticated: true, query: { ...query } });
  }

  listCategories(query: ListOptionsQuery = {}): Promise<Page<CategoryListItem>> {
    return this.call('GET', '/api/v1/categories', { authenticated: true, query: { ...query } });
  }

  listBrands(query: ListOptionsQuery = {}): Promise<Page<BrandListItem>> {
    return this.call('GET', '/api/v1/brands', { authenticated: true, query: { ...query } });
  }

  listUnits(query: ListOptionsQuery = {}): Promise<Page<UnitListItem>> {
    return this.call('GET', '/api/v1/units', { authenticated: true, query: { ...query } });
  }

  listShelves(query: ListShelvesQuery = {}): Promise<ShelfPage> {
    return this.call<ShelfPage>('GET', '/api/v1/shelves', { authenticated: true, query: { ...query } });
  }

  /** Assignment history of a variant, newest first per the contract (Catalog.Read). */
  listVariantShelfAssignments(variantId: VariantId): Promise<ShelfAssignmentList> {
    return this.call<ShelfAssignmentList>('GET', `${variantPath(variantId)}/shelf-assignments`, { authenticated: true });
  }

  /** Same as getVariant plus the variant-wide ETag needed by the catalog updates (needs Catalog.Read and Stock.Read). */
  getVariantVersioned(variantId: VariantId): Promise<Versioned<ProductVariantDetail>> {
    return this.versioned('GET', variantPath(variantId), {});
  }

  getProductFamily(productFamilyId: EntityId): Promise<Versioned<ProductFamilyDetail>> {
    return this.versioned('GET', entityPath('product-families', productFamilyId), {});
  }

  /** Category with its attribute definitions and the category ETag (needs Catalog.Read). */
  getCategory(categoryId: EntityId): Promise<Versioned<CategoryDetail>> {
    return this.versioned('GET', entityPath('categories', categoryId), {});
  }

  // ---- Catalog writes (permission Catalog.Manage, Manager; no idempotency key, ADR-047) -----

  createBrand(request: BrandRequest): Promise<Versioned<BrandDetail>> {
    return this.versioned('POST', '/api/v1/brands', { body: request, csrf: true });
  }

  /** `etag` is the brand's ETag last read (`BrandDetail.etag` or the header); stale is 409 STALE_VERSION, missing 428. */
  updateBrand(brandId: EntityId, request: BrandRequest, etag: string): Promise<Versioned<BrandDetail>> {
    return this.versioned('PUT', entityPath('brands', brandId), { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  async createProductFamily(request: ProductFamilyRequest): Promise<Versioned<ProductFamilyDetail> & { location: string | null }> {
    return this.created<ProductFamilyDetail>('/api/v1/product-families', request);
  }

  updateProductFamily(productFamilyId: EntityId, request: ProductFamilyRequest, etag: string): Promise<Versioned<ProductFamilyDetail>> {
    return this.versioned('PUT', entityPath('product-families', productFamilyId), {
      body: request,
      csrf: true,
      extraHeaders: { 'If-Match': etag },
    });
  }

  createVariant(productFamilyId: EntityId, request: CreateVariantRequest): Promise<Versioned<VariantCatalogDetail> & { location: string | null }> {
    return this.created<VariantCatalogDetail>(`${entityPath('product-families', productFamilyId)}/variants`, request);
  }

  updateVariant(variantId: VariantId, request: UpdateVariantRequest, etag: string): Promise<Versioned<VariantCatalogDetail>> {
    return this.versioned('PUT', variantPath(variantId), { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** Replaces the COMPLETE attribute value set of a variant (variant-wide ETag, no Stock.Read needed). */
  replaceVariantAttributes(variantId: VariantId, request: ReplaceVariantAttributesRequest, etag: string): Promise<Versioned<VariantCatalogDetail>> {
    return this.versioned('PUT', `${variantPath(variantId)}/attributes`, { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  listSuppliers(query: ListSuppliersQuery = {}): Promise<SupplierPage> {
    return this.call<SupplierPage>('GET', '/api/v1/suppliers', { authenticated: true, query: { ...query } });
  }

  getSupplier(supplierId: EntityId): Promise<Versioned<Supplier>> {
    return this.versioned('GET', entityPath('suppliers', supplierId), {});
  }

  /** The variant's suppliers with the variant-wide ETag (Catalog.Read). */
  getVariantSuppliers(variantId: VariantId): Promise<Versioned<VariantSupplierList>> {
    return this.versioned('GET', `${variantPath(variantId)}/suppliers`, {});
  }

  // Supplier writes need Supplier.Manage (Manager, Purchasing); no idempotency key (no stock moves).

  createSupplier(request: SupplierRequest): Promise<Versioned<Supplier>> {
    return this.versioned('POST', '/api/v1/suppliers', { body: request, csrf: true });
  }

  updateSupplier(supplierId: EntityId, request: SupplierRequest, etag: string): Promise<Versioned<Supplier>> {
    return this.versioned('PUT', entityPath('suppliers', supplierId), { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** No reactivation endpoint. */
  deactivateSupplier(supplierId: EntityId, etag: string): Promise<Versioned<Supplier>> {
    return this.versioned('POST', `${entityPath('suppliers', supplierId)}/deactivate`, { csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** Replaces the COMPLETE supplier list of a variant (variant-wide ETag). */
  replaceVariantSuppliers(variantId: VariantId, request: ReplaceVariantSuppliersRequest, etag: string): Promise<Versioned<VariantSupplierList>> {
    return this.versioned('PUT', `${variantPath(variantId)}/suppliers`, { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  createShelf(request: ShelfRequest): Promise<Versioned<Shelf>> {
    return this.versioned('POST', '/api/v1/shelves', { body: request, csrf: true });
  }

  updateShelf(shelfId: EntityId, request: ShelfRequest, etag: string): Promise<Versioned<Shelf>> {
    return this.versioned('PUT', entityPath('shelves', shelfId), { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** No reactivation endpoint. 409 IN_USE while an active variant is assigned. */
  deactivateShelf(shelfId: EntityId, etag: string): Promise<Versioned<Shelf>> {
    return this.versioned('POST', `${entityPath('shelves', shelfId)}/deactivate`, { csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** `shelfId: null` clears the assignment. Variant-wide ETag. */
  replaceVariantShelfAssignment(variantId: VariantId, request: ShelfAssignmentRequest, etag: string): Promise<Versioned<VariantCatalogDetail>> {
    return this.versioned('PUT', `${variantPath(variantId)}/shelf-assignment`, { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** Manager only. All four members are required keys (null = unset). Variant-wide ETag. */
  replaceVariantStockPolicy(variantId: VariantId, request: StockPolicyRequest, etag: string): Promise<Versioned<VariantCatalogDetail>> {
    return this.versioned('PUT', `${variantPath(variantId)}/stock-policy`, { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** No-op (200, current ETag) when already active. */
  activateVariant(variantId: VariantId, etag: string): Promise<Versioned<VariantCatalogDetail>> {
    return this.versioned('POST', `${variantPath(variantId)}/activate`, { csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  deactivateVariant(variantId: VariantId, etag: string): Promise<Versioned<VariantCatalogDetail>> {
    return this.versioned('POST', `${variantPath(variantId)}/deactivate`, { csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  createCategory(request: CategoryRequest): Promise<Versioned<CategoryDetail> & { location: string | null }> {
    return this.created<CategoryDetail>('/api/v1/categories', request);
  }

  updateCategory(categoryId: EntityId, request: CategoryRequest, etag: string): Promise<Versioned<CategoryDetail>> {
    return this.versioned('PUT', entityPath('categories', categoryId), { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  createAttributeDefinition(categoryId: EntityId, request: CreateAttributeDefinitionRequest): Promise<Versioned<AttributeDefinition>> {
    return this.versioned('POST', `${entityPath('categories', categoryId)}/attributes`, { body: request, csrf: true });
  }

  /** `key` is immutable and not part of the body. */
  updateAttributeDefinition(
    attributeDefinitionId: EntityId,
    request: UpdateAttributeDefinitionRequest,
    etag: string,
  ): Promise<Versioned<AttributeDefinition>> {
    return this.versioned('PUT', entityPath('attribute-definitions', attributeDefinitionId), {
      body: request,
      csrf: true,
      extraHeaders: { 'If-Match': etag },
    });
  }

  /** Sends the COMPLETE option list (not a patch). */
  replaceAttributeOptions(
    attributeDefinitionId: EntityId,
    request: ReplaceAttributeOptionsRequest,
    etag: string,
  ): Promise<Versioned<AttributeDefinition>> {
    return this.versioned('PUT', `${entityPath('attribute-definitions', attributeDefinitionId)}/options`, {
      body: request,
      csrf: true,
      extraHeaders: { 'If-Match': etag },
    });
  }

  // ---- Stock reads (permission Stock.Read) --------------------------------------------------

  getStockBalances(query: StockBalancesQuery = {}): Promise<StockBalancePage> {
    return this.call<StockBalancePage>('GET', '/api/v1/stock/balances', { authenticated: true, query: { ...query } });
  }

  /** Keyset paging: pass `nextCursor` back unchanged with the same filters; null means the last page. */
  getStockMovements(query: StockMovementsQuery = {}): Promise<StockMovementPage> {
    return this.call<StockMovementPage>('GET', '/api/v1/stock/movements', { authenticated: true, query: { ...query } });
  }

/** Audit log (Audit.View, Manager only). Keyset paging: pass `nextCursor` back unchanged with the same filters. */  listAuditEvents(query: AuditEventsQuery = {}): Promise<AuditEventPage> {    return this.call<AuditEventPage>('GET', '/api/v1/audit-events', { authenticated: true, query: { ...query } });  }
  listOpeningBalances(query: OpeningBalancesQuery = {}): Promise<OpeningBalancePage> {
    return this.call<OpeningBalancePage>('GET', '/api/v1/opening-balances', { authenticated: true, query: { ...query } });
  }

  getOpeningBalance(id: OpeningBalanceId): Promise<Versioned<OpeningBalance>> {
    return this.versioned('GET', documentPath(id), {});
  }

  // ---- Opening balance writes (permission OpeningBalance.Post, Manager) ---------------------

  /** No idempotency key (a duplicate draft has no stock effect). */
  async createOpeningBalance(lines: OpeningBalanceLineInput[]): Promise<CreatedOpeningBalance> {
    let location: string | null = null;
    const request: CreateOpeningBalanceRequest = { lines };
    const created = await this.versioned<OpeningBalance>('POST', '/api/v1/opening-balances', {
      body: request,
      csrf: true,
      onResponse: (response) => {
        location = response.headers.get('Location');
      },
    });
    return { ...created, location };
  }

  /** Replaces ALL lines of a draft. `etag` is the ETag last read; a stale one is 409 STALE_VERSION, a missing one 428. */
  replaceOpeningBalanceLines(id: OpeningBalanceId, lines: OpeningBalanceLineInput[], etag: string): Promise<Versioned<OpeningBalance>> {
    return this.versioned('PUT', `${documentPath(id)}/lines`, {
      body: { lines },
      csrf: true,
      extraHeaders: { 'If-Match': etag },
    });
  }

  /**
   * Posts a draft (creates the OPENING movements). Retrying with the SAME `idempotencyKey` is safe and returns the stored
   * result; use `newIdempotencyKey()` once per user action.
   */
  postOpeningBalance(id: OpeningBalanceId, etag: string, idempotencyKey: string): Promise<Versioned<OpeningBalance>> {
    return this.versioned('POST', `${documentPath(id)}/post`, {
      csrf: true,
      extraHeaders: { 'If-Match': etag, 'Idempotency-Key': idempotencyKey },
    });
  }

  cancelOpeningBalance(id: OpeningBalanceId, etag: string): Promise<Versioned<OpeningBalance>> {
    return this.versioned('POST', `${documentPath(id)}/cancel`, { csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  // ---- Simulated sales (reads: Stock.Read; createSale: Sales.Create; cancelSale: Sales.Cancel) ------

  listSales(query: SalesQuery = {}): Promise<SalePage> {
    return this.call<SalePage>('GET', '/api/v1/sales', { authenticated: true, query: { ...query } });
  }

  getSale(id: SaleId): Promise<Versioned<Sale>> {
    return this.versioned('GET', salePath(id), {});
  }

  /**
   * Creates a COMPLETED sale and reduces the shelf stock. Retrying with the SAME lines and `idempotencyKey` is safe and
   * replays the stored result; use `newIdempotencyKey()` once per user action.
   */
  async createSale(lines: SaleLineInput[], idempotencyKey: string): Promise<CreatedSale> {
    let location: string | null = null;
    const request: CreateSaleRequest = { lines };
    const created = await this.versioned<Sale>('POST', '/api/v1/sales', {
      body: request,
      csrf: true,
      extraHeaders: { 'Idempotency-Key': idempotencyKey },
      onResponse: (response) => {
        location = response.headers.get('Location');
      },
    });
    return { ...created, location };
  }

  /** Cancels a COMPLETED sale once, in full. `etag` is the ETag last read; the same `idempotencyKey` replays the result. */
  cancelSale(id: SaleId, reason: string, etag: string, idempotencyKey: string): Promise<Versioned<Sale>> {
    const request: CancelSaleRequest = { reason };
    return this.versioned('POST', `${salePath(id)}/cancel`, {
      body: request,
      csrf: true,
      extraHeaders: { 'If-Match': etag, 'Idempotency-Key': idempotencyKey },
    });
  }

  // ---- Stock counts (create: Stock.Count.Shelf/Warehouse; approve/reject: Stock.Adjust.Approve; cancel: the counter) ------

  listStockCounts(query: StockCountsQuery = {}): Promise<StockCountPage> {
    return this.call<StockCountPage>('GET', '/api/v1/stock-counts', { authenticated: true, query: { ...query } });
  }

  getStockCount(id: StockCountId): Promise<Versioned<StockCount>> {
    return this.versioned('GET', stockCountPath(id), {});
  }

  /** Submits a count (moves no stock). The same lines and `idempotencyKey` replay the stored result. */
  async createStockCount(lines: StockCountLineInput[], idempotencyKey: string): Promise<CreatedStockCount> {
    let location: string | null = null;
    const request: CreateStockCountRequest = { lines };
    const created = await this.versioned<StockCount>('POST', '/api/v1/stock-counts', {
      body: request,
      csrf: true,
      extraHeaders: { 'Idempotency-Key': idempotencyKey },
      onResponse: (response) => {
        location = response.headers.get('Location');
      },
    });
    return { ...created, location };
  }

  /** Posts the differences of a SUBMITTED count; the approver must not be the counter (403 FOUR_EYES_REQUIRED). */
  approveStockCount(id: StockCountId, etag: string, idempotencyKey: string): Promise<Versioned<StockCount>> {
    return this.versioned('POST', `${stockCountPath(id)}/approve`, {
      csrf: true,
      extraHeaders: { 'If-Match': etag, 'Idempotency-Key': idempotencyKey },
    });
  }

  rejectStockCount(id: StockCountId, etag: string): Promise<Versioned<StockCount>> {
    return this.versioned('POST', `${stockCountPath(id)}/reject`, { csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  cancelStockCount(id: StockCountId, etag: string): Promise<Versioned<StockCount>> {
    return this.versioned('POST', `${stockCountPath(id)}/cancel`, { csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  // ---- Replenishment requests (created only by the server; read: Stock.Read; edit/cancel: Replenishment.Edit) ------

  listReplenishmentRequests(query: ReplenishmentRequestsQuery = {}): Promise<ReplenishmentRequestPage> {
    return this.call<ReplenishmentRequestPage>('GET', '/api/v1/replenishment-requests', { authenticated: true, query: { ...query } });
  }

  getReplenishmentRequest(id: ReplenishmentRequestId): Promise<Versioned<ReplenishmentRequest>> {
    return this.versioned('GET', replenishmentPath(id), {});
  }

  /** Only while the request is CREATED (else 409 REQUEST_LOCKED). */
  changeReplenishmentQuantity(id: ReplenishmentRequestId, quantity: string, etag: string): Promise<Versioned<ReplenishmentRequest>> {
    const request: ChangeReplenishmentQuantityRequest = { quantity };
    return this.versioned('PUT', `${replenishmentPath(id)}/quantity`, { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  cancelReplenishmentRequest(id: ReplenishmentRequestId, reason: string, etag: string): Promise<Versioned<ReplenishmentRequest>> {
    const request: CancelReplenishmentRequestRequest = { reason };
    return this.versioned('POST', `${replenishmentPath(id)}/cancel`, { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** Reserves warehouse stock for the request (idempotent with the same key; 200 no-op when all is reserved). */
  prepareReplenishmentRequest(id: ReplenishmentRequestId, etag: string, idempotencyKey: string): Promise<Versioned<ReplenishmentRequest>> {
    return this.versioned('POST', `${replenishmentPath(id)}/prepare`, {
      csrf: true,
      extraHeaders: { 'If-Match': etag, 'Idempotency-Key': idempotencyKey },
    });
  }

  /** Releases the whole reservation and puts the request on hold. */
  holdReplenishmentRequest(id: ReplenishmentRequestId, reason: string, etag: string, idempotencyKey: string): Promise<Versioned<ReplenishmentRequest>> {
    const request: HoldReplenishmentRequestRequest = { reason };
    return this.versioned('POST', `${replenishmentPath(id)}/hold`, {
      body: request,
      csrf: true,
      extraHeaders: { 'If-Match': etag, 'Idempotency-Key': idempotencyKey },
    });
  }

  /** Ships reserved stock (201); the answer is the request with its NEW ETag, the shipment is the last of `shipments`. */
  createReplenishmentShipment(id: ReplenishmentRequestId, quantity: string, etag: string, idempotencyKey: string): Promise<Versioned<ReplenishmentRequest>> {
    const request: CreateReplenishmentShipmentRequest = { quantity };
    return this.versioned('POST', `${replenishmentPath(id)}/shipments`, {
      body: request,
      csrf: true,
      extraHeaders: { 'If-Match': etag, 'Idempotency-Key': idempotencyKey },
    });
  }

  /** Cancels what is still to ship; releases the reservation. The answer is the request with its NEW ETag. */
  cancelReplenishmentRemainder(id: ReplenishmentRequestId, reason: string, etag: string, idempotencyKey: string): Promise<Versioned<ReplenishmentRequest>> {
    const request: CancelReplenishmentRemainderRequest = { reason };
    return this.versioned('POST', `${replenishmentPath(id)}/cancel-remainder`, {
      body: request,
      csrf: true,
      extraHeaders: { 'If-Match': etag, 'Idempotency-Key': idempotencyKey },
    });
  }

  listReplenishmentShipments(query: ReplenishmentShipmentsQuery = {}): Promise<ReplenishmentShipmentPage> {
    return this.call<ReplenishmentShipmentPage>('GET', '/api/v1/replenishment-shipments', { authenticated: true, query: { ...query } });
  }

  getReplenishmentShipment(id: ReplenishmentShipmentId): Promise<Versioned<ReplenishmentShipmentDetail>> {
    return this.versioned('GET', shipmentPath(id), {});
  }

  /** Books what the shelf counted; less than shipped leaves a DISCREPANCY. The answer is the shipment with its NEW ETag. */
  receiveReplenishmentShipment(id: ReplenishmentShipmentId, receivedQuantity: string, etag: string, idempotencyKey: string): Promise<Versioned<ReplenishmentShipmentDetail>> {
    const request: ReceiveReplenishmentShipmentRequest = { receivedQuantity };
    return this.versioned('POST', `${shipmentPath(id)}/receive`, {
      body: request,
      csrf: true,
      extraHeaders: { 'If-Match': etag, 'Idempotency-Key': idempotencyKey },
    });
  }

  /** Settles the difference of a short receipt (return to the warehouse or write off). */
  resolveReplenishmentShipment(id: ReplenishmentShipmentId, resolution: ReplenishmentShipmentResolution, reason: string, etag: string, idempotencyKey: string): Promise<Versioned<ReplenishmentShipmentDetail>> {
    const request: ResolveReplenishmentShipmentRequest = { resolution, reason };
    return this.versioned('POST', `${shipmentPath(id)}/resolve`, {
      body: request,
      csrf: true,
      extraHeaders: { 'If-Match': etag, 'Idempotency-Key': idempotencyKey },
    });
  }

  listProcurementRequests(query: ProcurementRequestsQuery = {}): Promise<ProcurementRequestPage> {
    return this.call<ProcurementRequestPage>('GET', '/api/v1/procurement-requests', { authenticated: true, query: { ...query } });
  }

  getProcurementRequest(id: ProcurementRequestId): Promise<Versioned<ProcurementRequest>> {
    return this.versioned('GET', procurementPath(id), {});
  }

  // Procurement writes need Procurement.Approve (Manager, Purchasing); If-Match, no Idempotency-Key.

  changeProcurementQuantity(id: ProcurementRequestId, quantity: string, etag: string): Promise<Versioned<ProcurementRequest>> {
    const request: ChangeProcurementQuantityRequest = { quantity };
    return this.versioned('PUT', `${procurementPath(id)}/quantity`, { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** `null` clears the supplier; 409 SUPPLIER_NOT_MAPPED / SUPPLIER_INACTIVE otherwise. */
  changeProcurementSupplier(id: ProcurementRequestId, supplierId: EntityId | null, etag: string): Promise<Versioned<ProcurementRequest>> {
    const request: ChangeProcurementSupplierRequest = { supplierId };
    return this.versioned('PUT', `${procurementPath(id)}/supplier`, { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  // ---- Purchase orders (create: Procurement.Approve; close: PO.CloseShort, Manager only; reads: Stock.Read) --------------

  /** Approves 1..100 pending requests into ONE order. The same lines + `idempotencyKey` replay the stored result (`newIdempotencyKey()` once per action). */
  createPurchaseOrder(supplierId: EntityId, lines: PurchaseOrderLineInput[], idempotencyKey: string): Promise<Versioned<PurchaseOrder>> {
    const request: CreatePurchaseOrderRequest = { supplierId, lines };
    return this.versioned('POST', '/api/v1/purchase-orders', { body: request, csrf: true, extraHeaders: { 'Idempotency-Key': idempotencyKey } });
  }

  listPurchaseOrders(query: PurchaseOrdersQuery = {}): Promise<PurchaseOrderPage> {
    return this.call<PurchaseOrderPage>('GET', '/api/v1/purchase-orders', { authenticated: true, query: { ...query } });
  }

  getPurchaseOrder(id: PurchaseOrderId): Promise<Versioned<PurchaseOrder>> {
    return this.versioned('GET', purchaseOrderPath(id), {});
  }

  /** Closes the order at order level (CANCELLED when nothing was received, else CLOSED_SHORT). */
  closePurchaseOrder(id: PurchaseOrderId, reason: string, etag: string, idempotencyKey: string): Promise<Versioned<PurchaseOrder>> {
    const request: ClosePurchaseOrderRequest = { reason };
    return this.versioned('POST', `${purchaseOrderPath(id)}/close`, {
      body: request,
      csrf: true,
      extraHeaders: { 'If-Match': etag, 'Idempotency-Key': idempotencyKey },
    });
  }

  /** Home-page counters (Stock.Read); one read-only snapshot. */
  getDashboardSummary(): Promise<DashboardSummary> {
    return this.call<DashboardSummary>('GET', '/api/v1/dashboard/summary', { authenticated: true });
  }

  /** Sets the simulated shipment status and expected date (Procurement.Approve); no stock effect. Open orders only; needs the fresh ETag. */
  setPurchaseOrderShipment(id: PurchaseOrderId, shipmentStatus: SetPurchaseOrderShipmentRequest['shipmentStatus'], expectedDeliveryDate: string | null, etag: string): Promise<Versioned<PurchaseOrder>> {
    const request: SetPurchaseOrderShipmentRequest = { shipmentStatus, expectedDeliveryDate };
    return this.versioned('PUT', `${purchaseOrderPath(id)}/shipment`, { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** Books ONE delivery against the order (GoodsReceipt.Confirm); 201 with the updated order. Retry with the SAME key; a new action needs a new key and the fresh ETag. */
  createGoodsReceipt(id: PurchaseOrderId, lines: GoodsReceiptLineInput[], etag: string, idempotencyKey: string, note?: string): Promise<Versioned<PurchaseOrder>> {
    const request: CreateGoodsReceiptRequest = note === undefined ? { lines } : { note, lines };
    return this.versioned('POST', `${purchaseOrderPath(id)}/receipts`, {
      body: request,
      csrf: true,
      extraHeaders: { 'If-Match': etag, 'Idempotency-Key': idempotencyKey },
    });
  }

  rejectProcurementRequest(id: ProcurementRequestId, reason: string, etag: string): Promise<Versioned<ProcurementRequest>> {
    const request: RejectProcurementRequestRequest = { reason };
    return this.versioned('POST', `${procurementPath(id)}/reject`, { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  // ---- User management (Users.Manage, Manager only; no idempotency key; ETag = If-Match, 0.5.21) ---------------------------------

  listUsers(query: UsersQuery = {}): Promise<UserPage> {
    return this.call<UserPage>('GET', '/api/v1/users', { authenticated: true, query: { ...query } });
  }

  getUser(userId: string): Promise<Versioned<UserDetail>> {
    return this.versioned('GET', userPath(userId), {});
  }

  createUser(request: CreateUserRequest): Promise<Versioned<UserDetail>> {
    return this.versioned('POST', '/api/v1/users', { body: request, csrf: true });
  }

  updateUser(userId: string, request: UpdateUserRequest, etag: string): Promise<Versioned<UserDetail>> {
    return this.versioned('PUT', userPath(userId), { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  replaceUserRoles(userId: string, request: ReplaceUserRolesRequest, etag: string): Promise<Versioned<UserDetail>> {
    return this.versioned('PUT', `${userPath(userId)}/roles`, { body: request, csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  deactivateUser(userId: string, etag: string): Promise<Versioned<UserDetail>> {
    return this.versioned('POST', `${userPath(userId)}/deactivate`, { csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  reactivateUser(userId: string, etag: string): Promise<Versioned<UserDetail>> {
    return this.versioned('POST', `${userPath(userId)}/reactivate`, { csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** No If-Match. Sets mustChangePassword and revokes every session of the user; refused for the caller's own account. */
  resetUserPassword(userId: string, newPassword: string): Promise<Versioned<UserDetail>> {
    return this.versioned('POST', `${userPath(userId)}/reset-password`, { body: { newPassword }, csrf: true });
  }

  /** No If-Match. */
  revokeUserSessions(userId: string): Promise<void> {
    return this.call<void>('POST', `${userPath(userId)}/revoke-sessions`, { authenticated: true, csrf: true });
  }

  /** Any authenticated user, also while mustChangePassword is true. Other sessions end; the current one stays valid. */
  changeOwnPassword(request: ChangeOwnPasswordRequest): Promise<void> {
    return this.call<void>('POST', '/api/v1/auth/password', { authenticated: true, body: request, csrf: true });
  }

  // ---- Sales reports (Reports.View: Manager, Purchasing; contract 0.5.22) -----------------------------------------------------

  getSalesSummaryReport(query: SalesSummaryQuery): Promise<SalesSummaryReport> {
    return this.call<SalesSummaryReport>('GET', '/api/v1/reports/sales/summary', { authenticated: true, query: { ...query } });
  }

  getTopVariantsReport(query: TopVariantsQuery): Promise<TopVariantsReport> {
    return this.call<TopVariantsReport>('GET', '/api/v1/reports/sales/top-variants', { authenticated: true, query: { ...query } });
  }

  getSalesByGroupReport(query: SalesByGroupQuery): Promise<SalesByGroupReport> {
    return this.call<SalesByGroupReport>('GET', '/api/v1/reports/sales/by-group', { authenticated: true, query: { ...query } });
  }

  getShelfCoverReport(query: ShelfCoverQuery): Promise<ShelfCoverPage> {
    return this.call<ShelfCoverPage>('GET', '/api/v1/reports/shelf-cover', { authenticated: true, query: { ...query } });
  }

  // ---- Support requests (Support.Submit: all roles; Support.ViewAll: Manager; contract 0.5.23) ----------------------------------

  /** `scope: 'all'` needs Support.ViewAll. */
  listSupportRequests(query: SupportRequestsQuery = {}): Promise<SupportRequestPage> {
    return this.call<SupportRequestPage>('GET', '/api/v1/support-requests', { authenticated: true, query: { ...query } });
  }

  /** No Idempotency-Key: a retry after a lost response creates a second request (bounded by 10 per user and hour, 429). */
  async createSupportRequest(request: CreateSupportRequestRequest): Promise<Versioned<SupportRequestDetail> & { location: string | null }> {
    return this.created<SupportRequestDetail>('/api/v1/support-requests', request);
  }

  getSupportRequest(id: string): Promise<Versioned<SupportRequestDetail>> {
    return this.versioned('GET', `/api/v1/support-requests/${encodeURIComponent(id)}`, {});
  }

  /** Requester only. Every reply changes the ETag; use the one from this response for a later close. */
  addSupportMessage(id: string, request: AddSupportMessageRequest): Promise<Versioned<SupportRequestDetail>> {
    return this.versioned('POST', `/api/v1/support-requests/${encodeURIComponent(id)}/messages`, { body: request, csrf: true });
  }

  /** The requester or a Support.ViewAll holder; terminal. */
  closeSupportRequest(id: string, etag: string): Promise<Versioned<SupportRequestDetail>> {
    return this.versioned('POST', `/api/v1/support-requests/${encodeURIComponent(id)}/close`, { csrf: true, extraHeaders: { 'If-Match': etag } });
  }

  /** Support.ViewAll (Manager). Keyset paging: pass `nextCursor` back unchanged. */
  listSupportActions(query: SupportActionsQuery = {}): Promise<SupportActionPage> {
    return this.call<SupportActionPage>('GET', '/api/v1/support-actions', { authenticated: true, query: { ...query } });
  }

  // ---- Internals ----------------------------------------------------------------------------

  /** A POST that creates a resource: the document with its ETag and the `Location` header (null when absent). */
  private async created<T>(path: string, body: unknown): Promise<Versioned<T> & { location: string | null }> {
    let location: string | null = null;
    const created = await this.versioned<T>('POST', path, {
      body,
      csrf: true,
      onResponse: (response) => {
        location = response.headers.get('Location');
      },
    });
    return { ...created, location };
  }

  /** An authenticated call whose success response must carry an `ETag`. */
  private async versioned<T>(method: string, path: string, options: CallOptions): Promise<Versioned<T>> {
    let etag: string | null = null;
    const previous = options.onResponse;
    const value = await this.call<T>(method, path, {
      ...options,
      authenticated: true,
      onResponse: (response) => {
        etag = response.headers.get('ETag');
        previous?.(response);
      },
    });
    if (etag === null) {
      throw new InvalidResponseError(200);
    }
    return { value, etag };
  }

  private requireTokenStore(): TokenStore {
    if (!this.options.tokenStore) {
      throw new Error('This operation needs ApiClientOptions.tokenStore (mobile bearer channel).');
    }
    return this.options.tokenStore;
  }

  /** One request with channel handling: antiforgery retry (cookie) or refresh-and-retry (bearer). */
  private async call<T>(method: string, path: string, options: CallOptions = {}): Promise<T> {
    const store = this.options.tokenStore;
    if (options.authenticated && store) {
      return this.callWithBearer<T>(method, path, options, store);
    }
    try {
      return await this.rawRequest<T>(method, path, { ...options, headers: this.csrfHeaders(options) });
    } catch (error) {
      if (options.csrf && error instanceof ApiError && error.status === 403 && error.code === 'CSRF_TOKEN_INVALID') {
        await this.getCsrfToken();
        return this.rawRequest<T>(method, path, { ...options, headers: this.csrfHeaders(options) });
      }
      throw error;
    }
  }

  private async callWithBearer<T>(method: string, path: string, options: CallOptions, store: TokenStore): Promise<T> {
    let tokens = await store.load();
    if (!tokens) {
      throw new ApiError(401);
    }
    if (Date.parse(tokens.accessTokenExpiresAt) - this.now() < ACCESS_TOKEN_SKEW_MS) {
      tokens = await this.refresh(tokens);
    }
    try {
      return await this.rawRequest<T>(method, path, { ...options, headers: bearer(tokens) });
    } catch (error) {
      if (!(error instanceof ApiError && error.status === 401)) {
        throw error;
      }
      // Access token rejected (e.g. revoked): one refresh attempt, then give up.
      tokens = await this.refresh(tokens);
      return this.rawRequest<T>(method, path, { ...options, headers: bearer(tokens) });
    }
  }

  /**
   * Single-flight refresh (ADR-038 D5: no grace window). The new refresh token is persisted BEFORE the new access
   * token is used. A rejected refresh token ends the session locally; network failures keep the tokens.
   */
  private refresh(current: StoredTokens): Promise<StoredTokens> {
    const store = this.requireTokenStore();
    this.refreshInFlight ??= (async () => {
      try {
        // ADR-052: another call may already have rotated the token; resending the old one would revoke the session.
        const latest = await store.load();
        if (!latest || this.signingOut) {
          throw new ApiError(401); // signed out meanwhile: never revive the session
        }
        if (latest.refreshToken !== current.refreshToken) {
          return latest;
        }
        const response = await this.rawRequest<TokenResponse>('POST', '/api/v1/auth/token/refresh', {
          body: { refreshToken: current.refreshToken },
        });
        const next = toStoredTokens(response);
        await store.save(next);
        return next;
      } catch (error) {
        if (error instanceof ApiError && error.status === 401) {
          await store.save(null);
          this.options.onSessionExpired?.();
        }
        throw error;
      } finally {
        this.refreshInFlight = null;
      }
    })();
    return this.refreshInFlight;
  }

  private csrfHeaders(options: CallOptions): Record<string, string> {
    if (!options.csrf) {
      return {};
    }
    const token = this.options.readCsrfToken?.();
    return token ? { 'X-XSRF-TOKEN': token } : {};
  }

  private async rawRequest<T = void>(
    method: string,
    path: string,
    options: CallOptions & { headers?: Record<string, string> } = {},
  ): Promise<T> {
    const headers: Record<string, string> = { Accept: 'application/json', ...options.extraHeaders, ...options.headers };
    let body: string | undefined;
    if (options.body !== undefined) {
      headers['Content-Type'] = 'application/json';
      body = JSON.stringify(options.body);
    }

    const controller = new AbortController();
    const timeoutMs = this.options.timeoutMs ?? DEFAULT_TIMEOUT_MS;
    const timer = timeoutMs > 0 ? setTimeout(() => controller.abort(), timeoutMs) : undefined;
    try {
      let response: Response;
      try {
        response = await this.fetchFn(this.options.baseUrl + path + toQueryString(options.query), {
          method,
          headers,
          body,
          credentials: this.options.credentials ?? 'same-origin',
          cache: 'no-store',
          redirect: 'error',
          signal: controller.signal,
        });
      } catch (error) {
        throw new NetworkError(error, controller.signal.aborted);
      }

      if (response.ok) {
        options.onResponse?.(response);
        if (response.status === 204) {
          return undefined as T;
        }
        try {
          return (await response.json()) as T;
        } catch (error) {
          if (controller.signal.aborted) {
            throw new NetworkError(error, true);
          }
          throw new InvalidResponseError(response.status);
        }
      }
      throw await toApiError(response);
    } finally {
      if (timer !== undefined) {
        clearTimeout(timer);
      }
    }
  }
}

function variantPath(variantId: VariantId): string {
  if (!Number.isInteger(variantId) || variantId < 1 || variantId > 2147483647) {
    throw new RangeError('variantId must be an integer in 1..2147483647');
  }
  return `/api/v1/variants/${variantId}`;
}

function entityPath(collection: 'brands' | 'product-families' | 'categories' | 'attribute-definitions' | 'shelves' | 'suppliers', id: EntityId): string {
  if (!Number.isInteger(id) || id < 1 || id > 2147483647) {
    throw new RangeError('id must be an integer in 1..2147483647');
  }
  return `/api/v1/${collection}/${id}`;
}

function documentPath(id: OpeningBalanceId): string {
  if (!Number.isInteger(id) || id < 1 || id > MAX_DOCUMENT_ID) {
    throw new RangeError('openingBalanceId must be an integer in 1..9007199254740991');
  }
  return `/api/v1/opening-balances/${id}`;
}

function salePath(id: SaleId): string {
  if (!Number.isInteger(id) || id < 1 || id > MAX_DOCUMENT_ID) {
    throw new RangeError('saleId must be an integer in 1..9007199254740991');
  }
  return `/api/v1/sales/${id}`;
}

function bearer(tokens: StoredTokens): Record<string, string> {
  return { Authorization: `Bearer ${tokens.accessToken}` };
}

function toStoredTokens(response: TokenResponse): StoredTokens {
  return {
    accessToken: response.accessToken,
    accessTokenExpiresAt: response.accessTokenExpiresAt,
    refreshToken: response.refreshToken,
    refreshTokenExpiresAt: response.refreshTokenExpiresAt,
  };
}

function toQueryString(query?: Query): string {
  if (!query) {
    return '';
  }
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(query)) {
    if (Array.isArray(value)) {
      for (const item of value) {
        params.append(key, String(item));
      }
    } else if (value !== undefined) {
      params.set(key, String(value));
    }
  }
  const text = params.toString();
  return text ? `?${text}` : '';
}

async function toApiError(response: Response): Promise<ApiError> {
  let problem: ProblemDetails | undefined;
  try {
    const parsed: unknown = await response.json();
    if (parsed && typeof parsed === 'object' && 'code' in parsed) {
      problem = parsed as ProblemDetails;
    }
  } catch {
    // Not JSON (proxy error page, empty body): status alone drives the UI.
  }
  const retryAfter = Number(response.headers.get('Retry-After'));
  return new ApiError(response.status, problem, Number.isFinite(retryAfter) && retryAfter > 0 ? retryAfter : undefined);
}

function procurementPath(id: ProcurementRequestId): string {
  if (!Number.isInteger(id) || id < 1 || id > MAX_DOCUMENT_ID) {
    throw new RangeError('procurementRequestId must be an integer in 1..9007199254740991');
  }
  return `/api/v1/procurement-requests/${id}`;
}

function purchaseOrderPath(id: PurchaseOrderId): string {
  if (!Number.isInteger(id) || id < 1 || id > MAX_DOCUMENT_ID) {
    throw new RangeError('purchaseOrderId must be an integer in 1..9007199254740991');
  }
  return `/api/v1/purchase-orders/${id}`;
}

function shipmentPath(id: ReplenishmentShipmentId): string {
  if (!Number.isInteger(id) || id < 1 || id > MAX_DOCUMENT_ID) {
    throw new RangeError('replenishmentShipmentId must be an integer in 1..9007199254740991');
  }
  return `/api/v1/replenishment-shipments/${id}`;
}

function replenishmentPath(id: ReplenishmentRequestId): string {
  if (!Number.isInteger(id) || id < 1 || id > MAX_DOCUMENT_ID) {
    throw new RangeError('replenishmentRequestId must be an integer in 1..9007199254740991');
  }
  return `/api/v1/replenishment-requests/${id}`;
}

function stockCountPath(id: StockCountId): string {
  if (!Number.isInteger(id) || id < 1 || id > MAX_DOCUMENT_ID) {
    throw new RangeError('stockCountId must be an integer in 1..9007199254740991');
  }
  return `/api/v1/stock-counts/${id}`;
}

function userPath(userId: string): string {
  if (!/^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/.test(userId)) {
    throw new RangeError('userId must be a UUID');
  }
  return `/api/v1/users/${userId}`;
}
