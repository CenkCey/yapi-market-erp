using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPurchaseOrderShipment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "ExpectedDeliveryDate",
                table: "PurchaseOrders",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShipmentStatus",
                table: "PurchaseOrders",
                type: "varchar(24)",
                unicode: false,
                maxLength: 24,
                nullable: false,
                defaultValue: "AWAITING_SHIPMENT");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PurchaseOrders_ShipmentStatus",
                table: "PurchaseOrders",
                sql: "[ShipmentStatus] IN ('AWAITING_SHIPMENT', 'IN_TRANSIT')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PurchaseOrders_ShipmentStatus",
                table: "PurchaseOrders");

            migrationBuilder.DropColumn(
                name: "ExpectedDeliveryDate",
                table: "PurchaseOrders");

            migrationBuilder.DropColumn(
                name: "ShipmentStatus",
                table: "PurchaseOrders");
        }
    }
}
