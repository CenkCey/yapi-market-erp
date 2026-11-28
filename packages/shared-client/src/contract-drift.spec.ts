import { describe, expect, it } from 'vitest';
import openapi from '../../../docs/contracts/openapi.yaml?raw';
import {
  ERROR_CODES,
  MOVEMENT_REFERENCE_TYPES,
  MOVEMENT_TYPES,
  OPENING_BALANCE_SORTS,
  OPENING_BALANCE_STATUSES,
  SALE_SORTS,
  COUNT_LOCATIONS,
  STOCK_COUNT_REASONS,
  STOCK_COUNT_SORTS,
  STOCK_COUNT_STATUSES,
  REPLENISHMENT_EVENT_TYPES,
  REPLENISHMENT_SHIPMENT_STATUSES,
  REPLENISHMENT_SHIPMENT_RESOLUTIONS,
  REPLENISHMENT_SHIPMENT_SORTS,
  REPLENISHMENT_SORTS,
  REPLENISHMENT_STATUSES,
  REPLENISHMENT_TRIGGER_TYPES,
  SALE_STATUSES,
  ATTRIBUTE_TYPES,
  SHELF_SORTS,
  SUPPLIER_SORTS,
  PROCUREMENT_STATUSES,
  PROCUREMENT_EVENT_TYPES,
  PROCUREMENT_TRIGGER_TYPES,
  PROCUREMENT_SORTS,
  OPENING_LOCATION_CODES,
  PERMISSIONS,
  SUPPORT_CATEGORIES,
  SUPPORT_PRIORITIES,
  SUPPORT_STATUSES,
  SUPPORT_CLIENT_CHANNELS,
  SUPPORT_REALMS,
  SUPPORT_EVENT_TYPES,
  ROLES,
  STOCK_BALANCE_SORTS,
  STOCK_LOCATION_CODES,
  VARIANT_SORTS,
  type AttributeDefinition,
  type AttributeOption,
  type AttributeOptionInput,
  type AttributeValue,
  type AttributeValueInput,
  type BrandDetail,
  type BrandRequest,
  type BrandSummary,
  type CategoryDetail,
  type CategoryRequest,
  type CategoryListItem,
  type CategorySummary,
  type CreateAttributeDefinitionRequest,
  type CreateOpeningBalanceRequest,
  type CreateVariantRequest,
  type CurrentUser,
  type LocationBalance,
  type MovementReference,
  type OpeningBalanceConflict,
  type OpeningBalance,
  type OpeningBalanceLine,
  type OpeningBalanceLineInput,
  type OpeningBalanceListItem,
  type OpeningBalancePage,
  type CancelSaleRequest,
  type CancelReplenishmentRequestRequest,
  type CreateReplenishmentShipmentRequest,
  type HoldReplenishmentRequestRequest,
  type ReplenishmentShipment,
  type ReplenishmentShipmentDetail,
  type ReplenishmentShipmentPage,
  type ReceiveReplenishmentShipmentRequest,
  type ResolveReplenishmentShipmentRequest,
  type CancelReplenishmentRemainderRequest,
  type ChangeReplenishmentQuantityRequest,
  type ReplenishmentEvent,
  type ReplenishmentRequest,
  type ReplenishmentRequestListItem,
  type ReplenishmentRequestPage,
  type CreateStockCountRequest,
  type StockCount,
  type StockCountLine,
  type StockCountLineInput,
  type StockCountListItem,
  type StockCountPage,
  type CreateSaleRequest,
  type Sale,
  type SaleLine,
  type SaleLineInput,
  type SaleListItem,
  type SalePage,
  type Page,
  type ProblemDetails,
  type ProductFamilyDetail,
  type ProductFamilyRequest,
  type ProductFamilySummary,
  type ProductVariantDetail,
  type ProductVariantListItem,
  type ReplaceAttributeOptionsRequest,
  type ReplaceOpeningBalanceLinesRequest,
  type ReplaceVariantAttributesRequest,
  type Shelf,
  type ShelfAssignment,
  type ShelfAssignmentList,
  type ShelfAssignmentRequest,
  type ShelfPage,
  type Supplier,
  type ProcurementNeed,
  type ProcurementEvent,
  type ProcurementRequest,
  type ProcurementRequestListItem,
  type ProcurementRequestPage,
  type ChangeProcurementQuantityRequest,
  type ChangeProcurementSupplierRequest,
  type RejectProcurementRequestRequest,
  PURCHASE_ORDER_STATUSES,
  PURCHASE_ORDER_SHIPMENT_STATUSES,
  PURCHASE_ORDER_SORTS,
  type PurchaseOrderLine,
  type PurchaseOrder,
  type PurchaseOrderListItem,
  type PurchaseOrderPage,
  type PurchaseOrderLineInput,
  type CreatePurchaseOrderRequest,
  type ClosePurchaseOrderRequest,
  type SetPurchaseOrderShipmentRequest,
  type DashboardSummary,
  type DashboardUrgent,
  type DashboardUrgentItem,
  type CreateGoodsReceiptRequest,
  type GoodsReceiptLineInput,
  type SupplierPage,
  type SupplierRequest,
  type SupplierSummary,
  type ReplaceVariantSuppliersRequest,
  type VariantSupplier,
  type VariantSupplierInput,
  type VariantSupplierList,
  type ShelfRequest,
  type ShelfSummary,
  type StockPolicy,
  type StockPolicyRequest,
  type StockBalanceItem,
  type StockBalancePage,
  type StockMovement,
  type StockMovementPage,
  type TokenResponse,
  type UnitSummary,
  type UpdateAttributeDefinitionRequest,
  type UpdateVariantRequest,
  type VariantCatalogDetail,
  type UserSummary,
  type VariantStock,
  AUDIT_EVENT_TYPES,
  PASSWORD_REJECTION_REASONS,
  USER_SORTS,
  type AuditChange,
  type AuditEvent,
  type AuditEventPage,
  type UserDetail,
  type UserPage,
  type SalesGroupItem,
  type SalesSummaryBucket,
  type SalesSummaryTotals,
  type ShelfCoverItem,
  type ShelfCoverPage,
  type CreateSupportRequestRequest,
  type AddSupportMessageRequest,
  type SupportMessage,
  type SupportEvent,
  type SupportRequestSummary,
  type SupportRequestDetail,
  type SupportRequestPage,
  type SupportAction,
  type SupportActionPage,
  type TopVariantItem,
} from './contract-types';

/**
 * Drift guard (hand-written types are TEMPORARY until a TS 6 compatible generator is approved).
 * It compares the contract-types.ts mirrors with docs/contracts/openapi.yaml: enum values and, per schema, the exact set of
 * property names and the required list. It does not validate property types; a generator is still the real fix.
 */

const lines = openapi.replace(/\r\n/g, '\n').split('\n');

function schemaBlock(name: string): string[] {
  const start = lines.findIndex((l) => l === `    ${name}:`);
  expect(start, `schema ${name} not found in openapi.yaml`).toBeGreaterThan(-1);
  const block: string[] = [];
  for (let i = start + 1; i < lines.length; i++) {
    const line = lines[i]!;
    if (line.trim() !== '' && !line.startsWith('     ')) {
      break; // next 4-space key or a shallower section
    }
    block.push(line);
  }
  return block;
}

function enumValues(name: string): string[] {
  const block = schemaBlock(name);
  const inline = block.map((l) => /^ {6}enum: \[(.*)\]\s*$/.exec(l)).find(Boolean);
  if (inline) {
    return inline[1]!.split(',').map((v) => v.trim().replace(/^'|'$/g, ''));
  }
  const at = block.findIndex((l) => l === '      enum:');
  expect(at, `schema ${name} has no enum`).toBeGreaterThan(-1);
  const values: string[] = [];
  for (let i = at + 1; i < block.length; i++) {
    const m = /^ {8}- (.+)$/.exec(block[i]!);
    if (!m) {
      break;
    }
    values.push(m[1]!.replace(/^'|'$/g, ''));
  }
  return values;
}

function propertyNames(name: string): string[] {
  const block = schemaBlock(name);
  const at = block.findIndex((l) => l === '      properties:');
  expect(at, `schema ${name} has no properties`).toBeGreaterThan(-1);
  const names: string[] = [];
  for (let i = at + 1; i < block.length; i++) {
    const line = block[i]!;
    if (line.trim() !== '' && !line.startsWith('        ')) {
      break;
    }
    const m = /^ {8}([A-Za-z][A-Za-z0-9]*):/.exec(line);
    if (m) {
      names.push(m[1]!);
    }
  }
  return names;
}

function requiredNames(name: string): string[] {
  const line = schemaBlock(name).find((l) => l.startsWith('      required:'));
  if (!line) {
    return [];
  }
  const m = /\[(.*)\]/.exec(line);
  if (!m) {
    // A block-style list would silently read as empty and hide drift: fail loudly instead.
    throw new Error(`schema ${name}: 'required' is not an inline list; extend the drift parser`);
  }
  return m[1]!.split(',').map((s) => s.trim()).filter(Boolean);
}

/** Compile-time exhaustive key maps: adding or removing a member in the TS type breaks `tsc` until this table follows. */
const keys = {
  ProductVariantDetail: {
    variantId: 1, sku: 1, salesPrice: 1, isActive: 1, unit: 1, productFamily: 1, stock: 1, attributeValues: 1, shelfAssignment: 1, stockPolicy: 1,
  } satisfies Record<keyof ProductVariantDetail, 1>,
  ProductVariantListItem: { variantId: 1, sku: 1, salesPrice: 1, isActive: 1, unit: 1, productFamily: 1 } satisfies Record<keyof ProductVariantListItem, 1>,
  ProductFamilySummary: { productFamilyId: 1, name: 1, brand: 1, category: 1 } satisfies Record<keyof ProductFamilySummary, 1>,
  BrandSummary: { brandId: 1, name: 1 } satisfies Record<keyof BrandSummary, 1>,
  CategorySummary: { categoryId: 1, name: 1 } satisfies Record<keyof CategorySummary, 1>,
  CategoryListItem: { categoryId: 1, name: 1, familyCount: 1 } satisfies Record<keyof CategoryListItem, 1>,
  UnitSummary: { unitId: 1, code: 1, name: 1, allowsFractionalQuantity: 1 } satisfies Record<keyof UnitSummary, 1>,
  ProductVariantPage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof Page<unknown>, 1>,
  CurrentUser: { userId: 1, userName: 1, displayName: 1, roles: 1, permissions: 1, mustChangePassword: 1 } satisfies Record<keyof CurrentUser, 1>,
  TokenResponse: {
    tokenType: 1, accessToken: 1, accessTokenExpiresAt: 1, refreshToken: 1, refreshTokenExpiresAt: 1, user: 1,
  } satisfies Record<keyof TokenResponse, 1>,
  ProblemDetails: { type: 1, title: 1, status: 1, detail: 1, instance: 1, traceId: 1, code: 1, errors: 1 } satisfies Record<keyof ProblemDetails, 1>,
  LocationBalance: { onHand: 1, reserved: 1, available: 1 } satisfies Record<keyof LocationBalance, 1>,
  VariantStock: { shelf: 1, warehouse: 1, inTransit: 1, total: 1, committed: 1 } satisfies Record<keyof VariantStock, 1>,
  StockBalanceItem: { variantId: 1, sku: 1, isActive: 1, unit: 1, productFamily: 1, stock: 1, shelfMinimum: 1, warehouseMinimum: 1, warehouseProjected: 1 } satisfies Record<keyof StockBalanceItem, 1>,
  StockBalancePage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof StockBalancePage, 1>,
  MovementReference: { type: 1, id: 1, lineId: 1 } satisfies Record<keyof MovementReference, 1>,
  UserSummary: { userId: 1, displayName: 1 } satisfies Record<keyof UserSummary, 1>,
  StockMovement: {
    movementId: 1, movementType: 1, variantId: 1, sku: 1, productFamilyName: 1, unit: 1, from: 1, to: 1, quantity: 1,
    reference: 1, reversalOfMovementId: 1, createdBy: 1, occurredAt: 1,
  } satisfies Record<keyof StockMovement, 1>,
  StockMovementPage: { items: 1, nextCursor: 1 } satisfies Record<keyof StockMovementPage, 1>,
  AuditChange: { field: 1, old: 1, new: 1 } satisfies Record<keyof AuditChange, 1>,
  AuditEvent: { id: 1, occurredAt: 1, eventType: 1, entityType: 1, entityId: 1, changes: 1, traceId: 1, actor: 1 } satisfies Record<keyof AuditEvent, 1>,
  AuditEventPage: { items: 1, nextCursor: 1 } satisfies Record<keyof AuditEventPage, 1>,
  UserDetail: { userId: 1, userName: 1, displayName: 1, roles: 1, isActive: 1, mustChangePassword: 1, createdAt: 1, deactivatedAt: 1, etag: 1 } satisfies Record<keyof UserDetail, 1>,
  UserPage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof UserPage, 1>,
  SalesSummaryTotals: { completedCount: 1, completedLineCount: 1, completedTotal: 1, cancelledCount: 1, cancelledTotal: 1, cancelRate: 1 } satisfies Record<keyof SalesSummaryTotals, 1>,
  SalesSummaryBucket: { bucketStart: 1, completedCount: 1, completedLineCount: 1, completedTotal: 1, cancelledCount: 1, cancelledTotal: 1 } satisfies Record<keyof SalesSummaryBucket, 1>,
  TopVariantItem: { variantId: 1, sku: 1, productFamilyName: 1, unit: 1, isActive: 1, quantity: 1, revenue: 1, saleCount: 1 } satisfies Record<keyof TopVariantItem, 1>,
  SalesGroupItem: { id: 1, name: 1, revenue: 1, saleCount: 1, lineCount: 1 } satisfies Record<keyof SalesGroupItem, 1>,
  ShelfCoverItem: { variantId: 1, sku: 1, productFamilyName: 1, unit: 1, shelfOnHand: 1, soldQuantity: 1, averagePerDay: 1, daysOfCover: 1, shelfMinimum: 1 } satisfies Record<keyof ShelfCoverItem, 1>,
  ShelfCoverPage: { from: 1, to: 1, elapsedDays: 1, items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof ShelfCoverPage, 1>,
  CreateSupportRequestRequest: { category: 1, priority: 1, title: 1, body: 1, clientChannel: 1, appVersion: 1, route: 1, lastTraceId: 1 } satisfies Record<keyof CreateSupportRequestRequest, 1>,
  AddSupportMessageRequest: { body: 1, lastTraceId: 1 } satisfies Record<keyof AddSupportMessageRequest, 1>,
  SupportMessage: { messageId: 1, authorRealm: 1, authorDisplayName: 1, isOwn: 1, body: 1, createdAt: 1 } satisfies Record<keyof SupportMessage, 1>,
  SupportEvent: { eventId: 1, eventType: 1, fromStatus: 1, toStatus: 1, actorRealm: 1, actorDisplayName: 1, traceId: 1, occurredAt: 1 } satisfies Record<keyof SupportEvent, 1>,
  SupportRequestSummary: { supportRequestId: 1, number: 1, category: 1, priority: 1, title: 1, status: 1, requesterDisplayName: 1, isOwn: 1, createdAt: 1, updatedAt: 1, etag: 1 } satisfies Record<keyof SupportRequestSummary, 1>,
  SupportRequestDetail: { supportRequestId: 1, number: 1, category: 1, priority: 1, title: 1, status: 1, requesterDisplayName: 1, isOwn: 1, createdAt: 1, updatedAt: 1, etag: 1, clientChannel: 1, appVersion: 1, route: 1, lastTraceId: 1, messages: 1, events: 1 } satisfies Record<keyof SupportRequestDetail, 1>,
  SupportRequestPage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof SupportRequestPage, 1>,
  SupportAction: { eventId: 1, supportRequestId: 1, number: 1, title: 1, eventType: 1, fromStatus: 1, toStatus: 1, actorRealm: 1, actorDisplayName: 1, traceId: 1, occurredAt: 1 } satisfies Record<keyof SupportAction, 1>,
  SupportActionPage: { items: 1, nextCursor: 1 } satisfies Record<keyof SupportActionPage, 1>,
  OpeningBalanceLineInput: { variantId: 1, location: 1, quantity: 1 } satisfies Record<keyof OpeningBalanceLineInput, 1>,
  OpeningBalanceLine: {
    lineId: 1, variantId: 1, sku: 1, productFamilyName: 1, unit: 1, isActive: 1, location: 1, quantity: 1,
  } satisfies Record<keyof OpeningBalanceLine, 1>,
  OpeningBalanceConflict: { variantId: 1, location: 1 } satisfies Record<keyof OpeningBalanceConflict, 1>,
  CreateOpeningBalanceRequest: { lines: 1 } satisfies Record<keyof CreateOpeningBalanceRequest, 1>,
  ReplaceOpeningBalanceLinesRequest: { lines: 1 } satisfies Record<keyof ReplaceOpeningBalanceLinesRequest, 1>,
  OpeningBalance: {
    openingBalanceId: 1, status: 1, lines: 1, createdAt: 1, createdBy: 1, postedAt: 1, postedBy: 1, cancelledAt: 1, cancelledBy: 1,
  } satisfies Record<keyof OpeningBalance, 1>,
  OpeningBalanceListItem: {
    openingBalanceId: 1, status: 1, lineCount: 1, createdAt: 1, createdBy: 1, postedAt: 1,
  } satisfies Record<keyof OpeningBalanceListItem, 1>,
  OpeningBalancePage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof OpeningBalancePage, 1>,
  SaleLineInput: { variantId: 1, quantity: 1 } satisfies Record<keyof SaleLineInput, 1>,
  CreateSaleRequest: { lines: 1 } satisfies Record<keyof CreateSaleRequest, 1>,
  CancelSaleRequest: { reason: 1 } satisfies Record<keyof CancelSaleRequest, 1>,
  SaleLine: {
    lineId: 1, variantId: 1, sku: 1, productFamilyName: 1, unit: 1, isActive: 1, quantity: 1, unitPrice: 1,
  } satisfies Record<keyof SaleLine, 1>,
  Sale: {
    saleId: 1, status: 1, lines: 1, createdAt: 1, createdBy: 1, cancelledAt: 1, cancelledBy: 1, cancelReason: 1,
  } satisfies Record<keyof Sale, 1>,
  SaleListItem: { saleId: 1, status: 1, lineCount: 1, createdAt: 1, createdBy: 1, cancelledAt: 1 } satisfies Record<keyof SaleListItem, 1>,
  SalePage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof SalePage, 1>,
  StockCountLineInput: { variantId: 1, location: 1, countedQuantity: 1, reason: 1, note: 1 } satisfies Record<keyof StockCountLineInput, 1>,
  CreateStockCountRequest: { lines: 1 } satisfies Record<keyof CreateStockCountRequest, 1>,
  StockCountLine: {
    lineId: 1, variantId: 1, sku: 1, productFamilyName: 1, unit: 1, isActive: 1, location: 1, systemQuantity: 1, countedQuantity: 1, reason: 1, note: 1,
  } satisfies Record<keyof StockCountLine, 1>,
  StockCount: { stockCountId: 1, status: 1, lines: 1, createdAt: 1, createdBy: 1, closedAt: 1, closedBy: 1 } satisfies Record<keyof StockCount, 1>,
  StockCountListItem: { stockCountId: 1, status: 1, lineCount: 1, createdAt: 1, createdBy: 1, closedAt: 1 } satisfies Record<keyof StockCountListItem, 1>,
  StockCountPage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof StockCountPage, 1>,
  ReplenishmentEvent: { eventId: 1, type: 1, oldQuantity: 1, newQuantity: 1, actor: 1, occurredAt: 1, reason: 1, shipmentId: 1 } satisfies Record<keyof ReplenishmentEvent, 1>,
  ReplenishmentRequest: {
    replenishmentRequestId: 1, variantId: 1, sku: 1, productFamilyName: 1, unit: 1, isActive: 1, status: 1, quantity: 1, initialQuantity: 1,
    triggerType: 1, triggerReferenceId: 1, shelfQuantityAtTrigger: 1, shelfMinimumAtTrigger: 1, createdAt: 1, cancelledAt: 1, cancelledBy: 1,
    cancelReason: 1, reserved: 1, shipped: 1, remaining: 1, cancelled: 1, preparedAt: 1, preparedBy: 1, shipments: 1, mayNoLongerBeNeeded: 1, events: 1,
  } satisfies Record<keyof ReplenishmentRequest, 1>,
  ReplenishmentShipment: { shipmentId: 1, quantity: 1, status: 1, shippedAt: 1, shippedBy: 1, receivedQuantity: 1, discrepancyQuantity: 1 } satisfies Record<keyof ReplenishmentShipment, 1>,
  ReplenishmentShipmentDetail: {
    shipmentId: 1, replenishmentRequestId: 1, variantId: 1, sku: 1, productFamilyName: 1, unit: 1, quantity: 1, status: 1, shippedAt: 1, shippedBy: 1,
    receivedQuantity: 1, discrepancyQuantity: 1, receivedAt: 1, receivedBy: 1, resolution: 1, resolutionReason: 1, resolvedAt: 1, resolvedBy: 1, etag: 1,
  } satisfies Record<keyof ReplenishmentShipmentDetail, 1>,
  ReplenishmentShipmentPage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof ReplenishmentShipmentPage, 1>,
  ReceiveReplenishmentShipmentRequest: { receivedQuantity: 1 } satisfies Record<keyof ReceiveReplenishmentShipmentRequest, 1>,
  ResolveReplenishmentShipmentRequest: { resolution: 1, reason: 1 } satisfies Record<keyof ResolveReplenishmentShipmentRequest, 1>,
  CancelReplenishmentRemainderRequest: { reason: 1 } satisfies Record<keyof CancelReplenishmentRemainderRequest, 1>,
  HoldReplenishmentRequestRequest: { reason: 1 } satisfies Record<keyof HoldReplenishmentRequestRequest, 1>,
  CreateReplenishmentShipmentRequest: { quantity: 1 } satisfies Record<keyof CreateReplenishmentShipmentRequest, 1>,
  ReplenishmentRequestListItem: {
    replenishmentRequestId: 1, variantId: 1, sku: 1, productFamilyName: 1, unit: 1, isActive: 1, status: 1, quantity: 1, triggerType: 1,
    createdAt: 1, cancelledAt: 1,
  } satisfies Record<keyof ReplenishmentRequestListItem, 1>,
  ReplenishmentRequestPage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof ReplenishmentRequestPage, 1>,
  ChangeReplenishmentQuantityRequest: { quantity: 1 } satisfies Record<keyof ChangeReplenishmentQuantityRequest, 1>,
  CancelReplenishmentRequestRequest: { reason: 1 } satisfies Record<keyof CancelReplenishmentRequestRequest, 1>,
  BrandListItem: { brandId: 1, name: 1, etag: 1 } satisfies Record<keyof BrandDetail, 1>,
  AttributeOption: { optionId: 1, value: 1, isActive: 1 } satisfies Record<keyof AttributeOption, 1>,
  AttributeDefinition: {
    attributeDefinitionId: 1, categoryId: 1, key: 1, name: 1, type: 1, isRequired: 1, options: 1, etag: 1,
  } satisfies Record<keyof AttributeDefinition, 1>,
  AttributeOptionInput: { optionId: 1, value: 1, isActive: 1 } satisfies Record<keyof AttributeOptionInput, 1>,
  CreateAttributeDefinitionRequest: { key: 1, name: 1, type: 1, isRequired: 1, options: 1 } satisfies Record<keyof CreateAttributeDefinitionRequest, 1>,
  UpdateAttributeDefinitionRequest: { name: 1, type: 1, isRequired: 1 } satisfies Record<keyof UpdateAttributeDefinitionRequest, 1>,
  ReplaceAttributeOptionsRequest: { options: 1 } satisfies Record<keyof ReplaceAttributeOptionsRequest, 1>,
  CategoryRequest: { name: 1 } satisfies Record<keyof CategoryRequest, 1>,
  CategoryDetail: { categoryId: 1, name: 1, attributes: 1, etag: 1 } satisfies Record<keyof CategoryDetail, 1>,
  BrandRequest: { name: 1 } satisfies Record<keyof BrandRequest, 1>,
  ProductFamilyRequest: { name: 1, categoryId: 1, brandId: 1 } satisfies Record<keyof ProductFamilyRequest, 1>,
  ProductFamilyDetail: { productFamilyId: 1, name: 1, brand: 1, category: 1, etag: 1 } satisfies Record<keyof ProductFamilyDetail, 1>,
  CreateVariantRequest: { sku: 1, unitId: 1, salesPrice: 1, attributeValues: 1, shelfId: 1 } satisfies Record<keyof CreateVariantRequest, 1>,
  UpdateVariantRequest: { sku: 1, unitId: 1, salesPrice: 1, attributeValues: 1 } satisfies Record<keyof UpdateVariantRequest, 1>,
  VariantCatalogDetail: {
    variantId: 1, sku: 1, salesPrice: 1, isActive: 1, unit: 1, productFamily: 1, attributeValues: 1, shelfAssignment: 1, stockPolicy: 1,
  } satisfies Record<keyof VariantCatalogDetail, 1>,
  ShelfRequest: { code: 1, name: 1 } satisfies Record<keyof ShelfRequest, 1>,
  ShelfSummary: { shelfId: 1, code: 1, name: 1, isActive: 1 } satisfies Record<keyof ShelfSummary, 1>,
  Shelf: { shelfId: 1, code: 1, name: 1, isActive: 1, etag: 1 } satisfies Record<keyof Shelf, 1>,
  ShelfPage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof ShelfPage, 1>,
  ProcurementNeed: { onHand: 1, reserved: 1, committed: 1, incoming: 1, projected: 1, warehouseMinimum: 1, targetStock: 1 } satisfies Record<keyof ProcurementNeed, 1>,
  ProcurementEvent: {
    eventId: 1, type: 1, oldQuantity: 1, newQuantity: 1, oldSupplier: 1, newSupplier: 1, reason: 1, purchaseOrderId: 1, actor: 1, occurredAt: 1,
  } satisfies Record<keyof ProcurementEvent, 1>,
  ProcurementRequest: {
    procurementRequestId: 1, variantId: 1, sku: 1, productFamilyName: 1, unit: 1, isActive: 1, status: 1, quantity: 1, suggestedQuantity: 1, supplier: 1,
    triggerType: 1, triggerReferenceId: 1, projectedAtTrigger: 1, minimumAtTrigger: 1, need: 1, createdAt: 1, convertedAt: 1, convertedBy: 1,
    rejectedAt: 1, rejectedBy: 1, rejectReason: 1, events: 1,
  } satisfies Record<keyof ProcurementRequest, 1>,
  ProcurementRequestListItem: {
    procurementRequestId: 1, variantId: 1, sku: 1, productFamilyName: 1, unit: 1, isActive: 1, status: 1, quantity: 1, suggestedQuantity: 1, supplier: 1,
    triggerType: 1, createdAt: 1, etag: 1,
  } satisfies Record<keyof ProcurementRequestListItem, 1>,
  ProcurementRequestPage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof ProcurementRequestPage, 1>,
  ChangeProcurementQuantityRequest: { quantity: 1 } satisfies Record<keyof ChangeProcurementQuantityRequest, 1>,
  ChangeProcurementSupplierRequest: { supplierId: 1 } satisfies Record<keyof ChangeProcurementSupplierRequest, 1>,
  RejectProcurementRequestRequest: { reason: 1 } satisfies Record<keyof RejectProcurementRequestRequest, 1>,
  PurchaseOrderLine: {
    lineId: 1, variantId: 1, sku: 1, productFamilyName: 1, unit: 1, procurementRequestId: 1, orderedQuantity: 1, receivedQuantity: 1, closedQuantity: 1, openQuantity: 1,
  } satisfies Record<keyof PurchaseOrderLine, 1>,
  PurchaseOrder: {
    purchaseOrderId: 1, supplier: 1, status: 1, lines: 1, createdAt: 1, createdBy: 1, closedAt: 1, closedBy: 1, closeReason: 1, etag: 1, shipmentStatus: 1, expectedDeliveryDate: 1,
  } satisfies Record<keyof PurchaseOrder, 1>,
  PurchaseOrderListItem: {
    purchaseOrderId: 1, supplier: 1, status: 1, lineCount: 1, createdAt: 1, createdBy: 1, closedAt: 1, etag: 1, shipmentStatus: 1, expectedDeliveryDate: 1,
  } satisfies Record<keyof PurchaseOrderListItem, 1>,
  PurchaseOrderPage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof PurchaseOrderPage, 1>,
  PurchaseOrderLineInput: { procurementRequestId: 1, quantity: 1, version: 1 } satisfies Record<keyof PurchaseOrderLineInput, 1>,
  CreatePurchaseOrderRequest: { supplierId: 1, lines: 1 } satisfies Record<keyof CreatePurchaseOrderRequest, 1>,
  ClosePurchaseOrderRequest: { reason: 1 } satisfies Record<keyof ClosePurchaseOrderRequest, 1>,
  SetPurchaseOrderShipmentRequest: { shipmentStatus: 1, expectedDeliveryDate: 1 } satisfies Record<keyof SetPurchaseOrderShipmentRequest, 1>,
  DashboardSummary: { storeDate: 1, criticalShelfSkus: 1, criticalWarehouseSkus: 1, openReplenishmentRequests: 1, pendingProcurementRequests: 1, openPurchaseOrders: 1, expectedReceipts: 1, todaySalesCount: 1, todaySalesTotal: 1, urgent: 1, recentMovements: 1 } satisfies Record<keyof DashboardSummary, 1>,
  DashboardUrgent: { items: 1, totalCount: 1 } satisfies Record<keyof DashboardUrgent, 1>,
  DashboardUrgentItem: { kind: 1, targetId: 1, variantId: 1, sku: 1, label: 1, since: 1 } satisfies Record<keyof DashboardUrgentItem, 1>,
  CreateGoodsReceiptRequest: { note: 1, lines: 1 } satisfies Record<keyof CreateGoodsReceiptRequest, 1>,
  GoodsReceiptLineInput: { lineId: 1, acceptedQuantity: 1, rejectedQuantity: 1, rejectReason: 1 } satisfies Record<keyof GoodsReceiptLineInput, 1>,
  SupplierRequest: { code: 1, name: 1, contactName: 1, phone: 1, email: 1, address: 1 } satisfies Record<keyof SupplierRequest, 1>,
  Supplier: { supplierId: 1, code: 1, name: 1, contactName: 1, phone: 1, email: 1, address: 1, isActive: 1, etag: 1 } satisfies Record<keyof Supplier, 1>,
  SupplierSummary: { supplierId: 1, code: 1, name: 1, isActive: 1 } satisfies Record<keyof SupplierSummary, 1>,
  SupplierPage: { items: 1, totalCount: 1, page: 1, pageSize: 1 } satisfies Record<keyof SupplierPage, 1>,
  VariantSupplierInput: { supplierId: 1, isDefault: 1 } satisfies Record<keyof VariantSupplierInput, 1>,
  ReplaceVariantSuppliersRequest: { suppliers: 1 } satisfies Record<keyof ReplaceVariantSuppliersRequest, 1>,
  VariantSupplier: { supplier: 1, isDefault: 1 } satisfies Record<keyof VariantSupplier, 1>,
  VariantSupplierList: { items: 1 } satisfies Record<keyof VariantSupplierList, 1>,
  ShelfAssignmentRequest: { shelfId: 1 } satisfies Record<keyof ShelfAssignmentRequest, 1>,
  ShelfAssignment: { shelf: 1, assignedAt: 1, endedAt: 1 } satisfies Record<keyof ShelfAssignment, 1>,
  ShelfAssignmentList: { items: 1 } satisfies Record<keyof ShelfAssignmentList, 1>,
  StockPolicy: { shelfMinimum: 1, shelfRequestQuantity: 1, warehouseMinimum: 1, targetStock: 1 } satisfies Record<keyof StockPolicy, 1>,
  StockPolicyRequest: { shelfMinimum: 1, shelfRequestQuantity: 1, warehouseMinimum: 1, targetStock: 1 } satisfies Record<keyof StockPolicyRequest, 1>,
  AttributeValueInput: { attributeDefinitionId: 1, optionId: 1, value: 1 } satisfies Record<keyof AttributeValueInput, 1>,
  AttributeValue: { attributeDefinitionId: 1, key: 1, name: 1, type: 1, optionId: 1, value: 1 } satisfies Record<keyof AttributeValue, 1>,
  ReplaceVariantAttributesRequest: { values: 1 } satisfies Record<keyof ReplaceVariantAttributesRequest, 1>,
};

const unit: UnitSummary = { unitId: 1, code: 'C', name: 'N', allowsFractionalQuantity: false };
const brand: BrandSummary = { brandId: 1, name: 'N' };
const category: CategorySummary = { categoryId: 1, name: 'N' };
const family: ProductFamilySummary = { productFamilyId: 1, name: 'N', brand, category };
const currentUser: CurrentUser = { userId: 'u', userName: 'n', displayName: 'd', roles: [], permissions: [], mustChangePassword: false };
const balance: LocationBalance = { onHand: '0.000', reserved: '0.000', available: '0.000' };
const stock: VariantStock = { shelf: balance, warehouse: balance, inTransit: balance, total: '0.000', committed: '0.000' };
const variantProbe: ProductVariantDetail = {
  variantId: 1, sku: 's', salesPrice: '0.00', isActive: true, unit, productFamily: family, stock, attributeValues: [], shelfAssignment: null,
  stockPolicy: { shelfMinimum: null, shelfRequestQuantity: null, warehouseMinimum: null, targetStock: null },
};
const listItemProbe: ProductVariantListItem = { variantId: 1, sku: 's', salesPrice: '0.00', isActive: true, unit, productFamily: family };
const user: UserSummary = { userId: 'u', displayName: 'd' };
const lineInput: OpeningBalanceLineInput = { variantId: 1, location: 'WAREHOUSE', quantity: '1.000' };
const lineRequest: CreateOpeningBalanceRequest = { lines: [lineInput] };

/** One object per schema holding exactly the members the contract marks required (optional members omitted on purpose). */
const requiredProbes: Record<string, object> = {
  ProductVariantDetail: variantProbe satisfies ProductVariantDetail,
  ProductVariantListItem: listItemProbe,
  ProductFamilySummary: family,
  BrandSummary: brand,
  CategorySummary: category,
  CategoryListItem: { ...category, familyCount: 0 } satisfies CategoryListItem,
  UnitSummary: unit,
  ProductVariantPage: { items: [], totalCount: 0, page: 1, pageSize: 1 } satisfies Page<unknown>,
  CurrentUser: currentUser,
  TokenResponse: {
    tokenType: 'Bearer', accessToken: 'a', accessTokenExpiresAt: 'x', refreshToken: 'r', refreshTokenExpiresAt: 'x', user: currentUser,
  } satisfies TokenResponse,
  ProblemDetails: { type: 't', title: 't', status: 400, detail: 'd', traceId: 'x', code: 'VALIDATION_FAILED' } satisfies ProblemDetails,
  LocationBalance: balance,
  VariantStock: stock,
  StockBalanceItem: { variantId: 1, sku: 's', isActive: true, unit, productFamily: family, stock, shelfMinimum: null, warehouseMinimum: '5.000', warehouseProjected: '-1.000' } satisfies StockBalanceItem,
  StockBalancePage: { items: [], totalCount: 0, page: 1, pageSize: 1 } satisfies StockBalancePage,
  MovementReference: { type: 'OPENING_BALANCE', id: 1, lineId: null } satisfies MovementReference,
  UserSummary: user,
  StockMovement: {
    movementId: 1, movementType: 'OPENING', variantId: 1, sku: 's', productFamilyName: 'f', unit, from: 'EXTERNAL_OPENING', to: 'WAREHOUSE',
    quantity: '1.000', reference: { type: 'OPENING_BALANCE', id: 1, lineId: 1 }, reversalOfMovementId: null, createdBy: user, occurredAt: 'x',
  } satisfies StockMovement,
  StockMovementPage: { items: [], nextCursor: null } satisfies StockMovementPage,
  OpeningBalanceLineInput: lineInput,
  OpeningBalanceLine: {
    lineId: 1, variantId: 1, sku: 's', productFamilyName: 'f', unit, isActive: true, location: 'WAREHOUSE', quantity: '1.000',
  } satisfies OpeningBalanceLine,
  OpeningBalanceConflict: { variantId: 1, location: 'WAREHOUSE' } satisfies OpeningBalanceConflict,
  CreateOpeningBalanceRequest: lineRequest,
  ReplaceOpeningBalanceLinesRequest: lineRequest satisfies ReplaceOpeningBalanceLinesRequest,
  OpeningBalance: {
    openingBalanceId: 1, status: 'DRAFT', lines: [], createdAt: 'x', createdBy: user, postedAt: null, postedBy: null, cancelledAt: null, cancelledBy: null,
  } satisfies OpeningBalance,
  OpeningBalanceListItem: { openingBalanceId: 1, status: 'DRAFT', lineCount: 0, createdAt: 'x', createdBy: user, postedAt: null } satisfies OpeningBalanceListItem,
  OpeningBalancePage: { items: [], totalCount: 0, page: 1, pageSize: 1 } satisfies OpeningBalancePage,
  ReplenishmentEvent: { eventId: 1, type: 'CREATED', oldQuantity: null, newQuantity: '1.000', actor: null, occurredAt: 'x', reason: null, shipmentId: null } satisfies ReplenishmentEvent,
  ReplenishmentRequest: {
    replenishmentRequestId: 1, variantId: 1, sku: 's', productFamilyName: 'f', unit, isActive: true, status: 'CREATED', quantity: '1.000',
    initialQuantity: '1.000', triggerType: 'SALE', triggerReferenceId: 1, shelfQuantityAtTrigger: '0.000', shelfMinimumAtTrigger: '1.000',
    createdAt: 'x', cancelledAt: null, cancelledBy: null, cancelReason: null, reserved: '0.000', shipped: '0.000', remaining: '1.000', cancelled: '0.000',
    preparedAt: null, preparedBy: null, shipments: [], mayNoLongerBeNeeded: false, events: [],
  } satisfies ReplenishmentRequest,
  ReplenishmentShipment: { shipmentId: 1, quantity: '1.000', status: 'IN_TRANSIT', shippedAt: 'x', shippedBy: user, receivedQuantity: null, discrepancyQuantity: null } satisfies ReplenishmentShipment,
  ReplenishmentShipmentDetail: {
    shipmentId: 1, replenishmentRequestId: 1, variantId: 1, sku: 's', productFamilyName: 'f', unit, quantity: '1.000', status: 'IN_TRANSIT', shippedAt: 'x', shippedBy: user,
    receivedQuantity: null, discrepancyQuantity: null, receivedAt: null, receivedBy: null, resolution: null, resolutionReason: null, resolvedAt: null, resolvedBy: null, etag: '"e"',
  } satisfies ReplenishmentShipmentDetail,
  ReplenishmentShipmentPage: { items: [], totalCount: 0, page: 1, pageSize: 1 } satisfies ReplenishmentShipmentPage,
  ReceiveReplenishmentShipmentRequest: { receivedQuantity: '1.000' } satisfies ReceiveReplenishmentShipmentRequest,
  ResolveReplenishmentShipmentRequest: { resolution: 'WRITE_OFF', reason: 'r' } satisfies ResolveReplenishmentShipmentRequest,
  CancelReplenishmentRemainderRequest: { reason: 'r' } satisfies CancelReplenishmentRemainderRequest,
  HoldReplenishmentRequestRequest: { reason: 'r' } satisfies HoldReplenishmentRequestRequest,
  CreateReplenishmentShipmentRequest: { quantity: '1.000' } satisfies CreateReplenishmentShipmentRequest,
  ReplenishmentRequestListItem: {
    replenishmentRequestId: 1, variantId: 1, sku: 's', productFamilyName: 'f', unit, isActive: true, status: 'CREATED', quantity: '1.000',
    triggerType: 'SALE', createdAt: 'x', cancelledAt: null,
  } satisfies ReplenishmentRequestListItem,
  ReplenishmentRequestPage: { items: [], totalCount: 0, page: 1, pageSize: 1 } satisfies ReplenishmentRequestPage,
  ChangeReplenishmentQuantityRequest: { quantity: '1.000' } satisfies ChangeReplenishmentQuantityRequest,
  CancelReplenishmentRequestRequest: { reason: 'r' } satisfies CancelReplenishmentRequestRequest,
  BrandListItem: { brandId: 1, name: 'N', etag: '"1"' } satisfies BrandDetail,
  AttributeOption: { optionId: 1, value: 'v', isActive: true } satisfies AttributeOption,
  AttributeDefinition: {
    attributeDefinitionId: 1, categoryId: 1, key: 'k', name: 'N', type: 'TEXT', isRequired: false, options: [], etag: '"1"',
  } satisfies AttributeDefinition,
  AttributeOptionInput: { optionId: null, value: 'v', isActive: true } satisfies AttributeOptionInput,
  CreateAttributeDefinitionRequest: { key: 'k', name: 'N', type: 'TEXT', isRequired: false } satisfies CreateAttributeDefinitionRequest,
  UpdateAttributeDefinitionRequest: { name: 'N', type: 'TEXT', isRequired: false } satisfies UpdateAttributeDefinitionRequest,
  ReplaceAttributeOptionsRequest: { options: [] } satisfies ReplaceAttributeOptionsRequest,
  CategoryRequest: { name: 'N' } satisfies CategoryRequest,
  CategoryDetail: { categoryId: 1, name: 'N', attributes: [], etag: '"1"' } satisfies CategoryDetail,
  BrandRequest: { name: 'N' } satisfies BrandRequest,
  ProductFamilyRequest: { name: 'N', categoryId: 1, brandId: null } satisfies ProductFamilyRequest,
  ProductFamilyDetail: { productFamilyId: 1, name: 'N', brand: null, category, etag: '"1"' } satisfies ProductFamilyDetail,
  CreateVariantRequest: { sku: 's', unitId: 1, salesPrice: '1.00' } satisfies CreateVariantRequest,
  UpdateVariantRequest: { sku: 's', unitId: 1, salesPrice: '1.00' } satisfies UpdateVariantRequest,
  VariantCatalogDetail: {
    variantId: 1, sku: 's', salesPrice: '1.00', isActive: true, unit, productFamily: family, attributeValues: [], shelfAssignment: null,
    stockPolicy: { shelfMinimum: null, shelfRequestQuantity: null, warehouseMinimum: null, targetStock: null },
  } satisfies VariantCatalogDetail,
  ShelfRequest: { code: 'A1', name: 'N' } satisfies ShelfRequest,
  ShelfSummary: { shelfId: 1, code: 'A1', name: 'N', isActive: true } satisfies ShelfSummary,
  Shelf: { shelfId: 1, code: 'A1', name: 'N', isActive: true, etag: '"1"' } satisfies Shelf,
  ShelfPage: { items: [], totalCount: 0, page: 1, pageSize: 1 } satisfies ShelfPage,
  ProcurementNeed: { onHand: '0.000', reserved: '0.000', committed: '0.000', incoming: '0.000', projected: '0.000', warehouseMinimum: null, targetStock: null } satisfies ProcurementNeed,
  ProcurementEvent: {
    eventId: 1, type: 'CREATED', oldQuantity: null, newQuantity: '1.000', oldSupplier: null, newSupplier: null, reason: null, purchaseOrderId: null, actor: null, occurredAt: 'x',
  } satisfies ProcurementEvent,
  ProcurementRequest: {
    procurementRequestId: 1, variantId: 1, sku: 's', productFamilyName: 'f', unit, isActive: true, status: 'PENDING_APPROVAL', quantity: '1.000',
    suggestedQuantity: '1.000', supplier: null, triggerType: 'SALE', triggerReferenceId: null, projectedAtTrigger: '0.000', minimumAtTrigger: '1.000',
    need: { onHand: '0.000', reserved: '0.000', committed: '0.000', incoming: '0.000', projected: '0.000', warehouseMinimum: null, targetStock: null },
    createdAt: 'x', convertedAt: null, convertedBy: null, rejectedAt: null, rejectedBy: null, rejectReason: null, events: [],
  } satisfies ProcurementRequest,
  ProcurementRequestListItem: {
    procurementRequestId: 1, variantId: 1, sku: 's', productFamilyName: 'f', unit, isActive: true, status: 'PENDING_APPROVAL', quantity: '1.000',
    suggestedQuantity: '1.000', supplier: null, triggerType: 'SALE', createdAt: 'x', etag: '"e"',
  } satisfies ProcurementRequestListItem,
  ProcurementRequestPage: { items: [], totalCount: 0, page: 1, pageSize: 1 } satisfies ProcurementRequestPage,
  ChangeProcurementQuantityRequest: { quantity: '1.000' } satisfies ChangeProcurementQuantityRequest,
  ChangeProcurementSupplierRequest: { supplierId: null } satisfies ChangeProcurementSupplierRequest,
  RejectProcurementRequestRequest: { reason: 'r' } satisfies RejectProcurementRequestRequest,
  PurchaseOrderLine: {
    lineId: 1, variantId: 1, sku: 's', productFamilyName: 'f', unit, procurementRequestId: 1, orderedQuantity: '1.000', receivedQuantity: '0.000',
    closedQuantity: '0.000', openQuantity: '1.000',
  } satisfies PurchaseOrderLine,
  PurchaseOrder: {
    purchaseOrderId: 1, supplier: { supplierId: 1, code: 'T1', name: 'N', isActive: true }, status: 'SUBMITTED', lines: [], createdAt: 'x', createdBy: user,
    closedAt: null, closedBy: null, closeReason: null, etag: '"e"', shipmentStatus: 'AWAITING_SHIPMENT', expectedDeliveryDate: null,
  } satisfies PurchaseOrder,
  PurchaseOrderListItem: {
    purchaseOrderId: 1, supplier: { supplierId: 1, code: 'T1', name: 'N', isActive: true }, status: 'SUBMITTED', lineCount: 1, createdAt: 'x', createdBy: user,
    closedAt: null, etag: '"e"', shipmentStatus: 'AWAITING_SHIPMENT', expectedDeliveryDate: null,
  } satisfies PurchaseOrderListItem,
  PurchaseOrderPage: { items: [], totalCount: 0, page: 1, pageSize: 1 } satisfies PurchaseOrderPage,
  PurchaseOrderLineInput: { procurementRequestId: 1, quantity: '1.000', version: '"e"' } satisfies PurchaseOrderLineInput,
  CreatePurchaseOrderRequest: { supplierId: 1, lines: [] } satisfies CreatePurchaseOrderRequest,
  ClosePurchaseOrderRequest: { reason: 'r' } satisfies ClosePurchaseOrderRequest,
  SetPurchaseOrderShipmentRequest: { shipmentStatus: 'IN_TRANSIT' } satisfies SetPurchaseOrderShipmentRequest,
  DashboardSummary: { storeDate: '2026-11-17', criticalShelfSkus: 0, criticalWarehouseSkus: 0, openReplenishmentRequests: 0, pendingProcurementRequests: 0, openPurchaseOrders: 0, expectedReceipts: 0, todaySalesCount: 0, todaySalesTotal: '0.00', urgent: { items: [], totalCount: 0 }, recentMovements: [] } satisfies DashboardSummary,
  DashboardUrgent: { items: [{ kind: 'RECEIPT_OVERDUE', targetId: 1, variantId: null, sku: null, label: null, since: '2026-11-19T00:00:00Z' }], totalCount: 1 } satisfies DashboardUrgent,
  DashboardUrgentItem: { kind: 'RECEIPT_OVERDUE', targetId: 1, variantId: null, sku: null, label: null, since: '2026-11-19T00:00:00Z' } satisfies DashboardUrgentItem,
  CreateGoodsReceiptRequest: { lines: [] } satisfies CreateGoodsReceiptRequest,
  GoodsReceiptLineInput: { lineId: 1, acceptedQuantity: '1.000', rejectedQuantity: '0.000' } satisfies GoodsReceiptLineInput,
  SupplierRequest: { code: 'T1', name: 'N', contactName: null, phone: null, email: null, address: null } satisfies SupplierRequest,
  Supplier: { supplierId: 1, code: 'T1', name: 'N', contactName: null, phone: null, email: null, address: null, isActive: true, etag: '"1"' } satisfies Supplier,
  SupplierSummary: { supplierId: 1, code: 'T1', name: 'N', isActive: true } satisfies SupplierSummary,
  SupplierPage: { items: [], totalCount: 0, page: 1, pageSize: 1 } satisfies SupplierPage,
  VariantSupplierInput: { supplierId: 1, isDefault: false } satisfies VariantSupplierInput,
  ReplaceVariantSuppliersRequest: { suppliers: [] } satisfies ReplaceVariantSuppliersRequest,
  VariantSupplier: { supplier: { supplierId: 1, code: 'T1', name: 'N', isActive: true }, isDefault: false } satisfies VariantSupplier,
  VariantSupplierList: { items: [] } satisfies VariantSupplierList,
  ShelfAssignmentRequest: { shelfId: null } satisfies ShelfAssignmentRequest,
  ShelfAssignment: { shelf: { shelfId: 1, code: 'A1', name: 'N', isActive: true }, assignedAt: 'x', endedAt: null } satisfies ShelfAssignment,
  ShelfAssignmentList: { items: [] } satisfies ShelfAssignmentList,
  StockPolicy: { shelfMinimum: null, shelfRequestQuantity: null, warehouseMinimum: null, targetStock: null } satisfies StockPolicy,
  StockPolicyRequest: { shelfMinimum: null, shelfRequestQuantity: null, warehouseMinimum: null, targetStock: null } satisfies StockPolicyRequest,
  AttributeValueInput: { attributeDefinitionId: 1, optionId: null, value: 'v' } satisfies AttributeValueInput,
  AttributeValue: { attributeDefinitionId: 1, key: 'k', name: 'N', type: 'TEXT', optionId: null, value: 'v' } satisfies AttributeValue,
  ReplaceVariantAttributesRequest: { values: [] } satisfies ReplaceVariantAttributesRequest,
};

describe('contract drift (openapi.yaml 0.5.x vs contract-types.ts)', () => {
  it('reads the expected contract version', () => {
    expect(openapi).toMatch(/^\s*version: 0\.5\.\d+\s*$/m);
  });

  it.each([
    ['ErrorCode', ERROR_CODES],
    ['Role', ROLES],
    ['Permission', PERMISSIONS],
    ['VariantSort', VARIANT_SORTS],
    ['StockLocationCode', STOCK_LOCATION_CODES],
    ['OpeningLocationCode', OPENING_LOCATION_CODES],
    ['MovementType', MOVEMENT_TYPES],
    ['MovementReferenceType', MOVEMENT_REFERENCE_TYPES],
    ['OpeningBalanceStatus', OPENING_BALANCE_STATUSES],
    ['StockBalanceSort', STOCK_BALANCE_SORTS],
    ['OpeningBalanceSort', OPENING_BALANCE_SORTS],
    ['SaleStatus', SALE_STATUSES],
    ['SaleSort', SALE_SORTS],
    ['StockCountStatus', STOCK_COUNT_STATUSES],
    ['CountLocationCode', COUNT_LOCATIONS],
    ['StockCountReason', STOCK_COUNT_REASONS],
    ['StockCountSort', STOCK_COUNT_SORTS],
    ['ReplenishmentStatus', REPLENISHMENT_STATUSES],
    ['ReplenishmentTriggerType', REPLENISHMENT_TRIGGER_TYPES],
    ['ReplenishmentEventType', REPLENISHMENT_EVENT_TYPES],
    ['ReplenishmentRequestSort', REPLENISHMENT_SORTS],
    ['ReplenishmentShipmentStatus', REPLENISHMENT_SHIPMENT_STATUSES],
    ['ReplenishmentShipmentResolution', REPLENISHMENT_SHIPMENT_RESOLUTIONS],
    ['ReplenishmentShipmentSort', REPLENISHMENT_SHIPMENT_SORTS],
    ['AttributeType', ATTRIBUTE_TYPES],
    ['ShelfSort', SHELF_SORTS],
    ['SupplierSort', SUPPLIER_SORTS],
    ['ProcurementStatus', PROCUREMENT_STATUSES],
    ['ProcurementEventType', PROCUREMENT_EVENT_TYPES],
    ['ProcurementTriggerType', PROCUREMENT_TRIGGER_TYPES],
    ['ProcurementRequestSort', PROCUREMENT_SORTS],
    ['PurchaseOrderStatus', PURCHASE_ORDER_STATUSES],
    ['PurchaseOrderShipmentStatus', PURCHASE_ORDER_SHIPMENT_STATUSES],
    ['PurchaseOrderSort', PURCHASE_ORDER_SORTS],
    ['AuditEventType', AUDIT_EVENT_TYPES],
    ['UserSort', USER_SORTS],
    ['PasswordRejectionReason', PASSWORD_REJECTION_REASONS],
    ['SupportCategory', SUPPORT_CATEGORIES],
    ['SupportPriority', SUPPORT_PRIORITIES],
    ['SupportStatus', SUPPORT_STATUSES],
    ['SupportClientChannel', SUPPORT_CLIENT_CHANNELS],
    ['SupportRealm', SUPPORT_REALMS],
    ['SupportEventType', SUPPORT_EVENT_TYPES],
  ] as const)('enum %s matches the contract values and order-insensitively', (name, values) => {
    expect([...values].sort()).toEqual(enumValues(name).sort());
  });

  it.each(Object.entries(keys))('schema %s has exactly the contract property names', (name, table) => {
    expect(Object.keys(table).sort()).toEqual(propertyNames(name).sort());
  });

  it.each(Object.entries(requiredProbes))('the YAML required list of %s equals the members the TS type requires', (name, probe) => {
    // `probe` is typed as the TS interface, so tsc fails when the TS type gains a required member the probe lacks.
    // The runtime comparison fails when the YAML required list changes (a field becoming optional or required).
    // Not covered: a TS member turning optional while the probe keeps providing it.
    expect(Object.keys(probe).sort()).toEqual([...requiredNames(name)].sort());
  });

  it('the paths used by the client exist in the contract', () => {
    for (const path of [
      '/api/v1/variants',
      '/api/v1/variants/{variantId}',
      '/api/v1/categories',
      '/api/v1/brands',
      '/api/v1/units',
      '/api/v1/brands/{brandId}',
      '/api/v1/categories/{categoryId}',
      '/api/v1/categories/{categoryId}/attributes',
      '/api/v1/attribute-definitions/{attributeDefinitionId}',
      '/api/v1/attribute-definitions/{attributeDefinitionId}/options',
      '/api/v1/product-families',
      '/api/v1/product-families/{productFamilyId}',
      '/api/v1/product-families/{productFamilyId}/variants',
      '/api/v1/variants/{variantId}/attributes',
      '/api/v1/shelves',
      '/api/v1/shelves/{shelfId}',
      '/api/v1/shelves/{shelfId}/deactivate',
      '/api/v1/procurement-requests',
      '/api/v1/procurement-requests/{procurementRequestId}',
      '/api/v1/procurement-requests/{procurementRequestId}/quantity',
      '/api/v1/procurement-requests/{procurementRequestId}/supplier',
      '/api/v1/procurement-requests/{procurementRequestId}/reject',
      '/api/v1/purchase-orders',
      '/api/v1/purchase-orders/{purchaseOrderId}',
      '/api/v1/purchase-orders/{purchaseOrderId}/close',
      '/api/v1/suppliers',
      '/api/v1/suppliers/{supplierId}',
      '/api/v1/suppliers/{supplierId}/deactivate',
      '/api/v1/variants/{variantId}/suppliers',
      '/api/v1/variants/{variantId}/shelf-assignment',
      '/api/v1/variants/{variantId}/shelf-assignments',
      '/api/v1/variants/{variantId}/stock-policy',
      '/api/v1/variants/{variantId}/activate',
      '/api/v1/variants/{variantId}/deactivate',
      '/api/v1/stock/balances',
      '/api/v1/stock/movements',
      '/api/v1/opening-balances',
      '/api/v1/opening-balances/{openingBalanceId}',
      '/api/v1/opening-balances/{openingBalanceId}/lines',
      '/api/v1/opening-balances/{openingBalanceId}/post',
      '/api/v1/opening-balances/{openingBalanceId}/cancel',
      '/api/v1/replenishment-requests',
      '/api/v1/replenishment-requests/{replenishmentRequestId}',
      '/api/v1/replenishment-requests/{replenishmentRequestId}/quantity',
      '/api/v1/replenishment-requests/{replenishmentRequestId}/cancel',
      '/api/v1/replenishment-requests/{replenishmentRequestId}/prepare',
      '/api/v1/replenishment-requests/{replenishmentRequestId}/hold',
      '/api/v1/replenishment-requests/{replenishmentRequestId}/shipments',
      '/api/v1/replenishment-requests/{replenishmentRequestId}/cancel-remainder',
      '/api/v1/replenishment-shipments',
      '/api/v1/replenishment-shipments/{replenishmentShipmentId}',
      '/api/v1/replenishment-shipments/{replenishmentShipmentId}/receive',
      '/api/v1/replenishment-shipments/{replenishmentShipmentId}/resolve',
      '/api/v1/support-requests',
      '/api/v1/support-requests/{supportRequestId}',
      '/api/v1/support-requests/{supportRequestId}/messages',
      '/api/v1/support-requests/{supportRequestId}/close',
      '/api/v1/support-actions',
      '/api/v1/auth/csrf',
      '/api/v1/auth/login',
      '/api/v1/auth/logout',
      '/api/v1/auth/me',
      '/api/v1/auth/token',
      '/api/v1/auth/token/refresh',
      '/api/v1/auth/token/revoke',
    ]) {
      expect(lines, path).toContain(`  ${path}:`);
    }
  });

  it('MoneyAmount stays a canonical decimal string pattern', () => {
    const block = schemaBlock('MoneyAmount').join('\n');
    expect(block).toContain('type: string');
    expect(block).toContain('[0-9]{2}');
  });
});
