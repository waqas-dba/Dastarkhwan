using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <summary>
    /// D-115: (N-10) widen ORD_Orders.OrderNumber from varchar(40) to
    /// varchar(128) — the DK-{branchCode}-{yyyyMMdd}-{seq:D4} format needs
    /// branch code (up to 80) + 17 characters, so 40 truncated legal branch
    /// codes at insert; (N-04) add ORD_Orders.AmountRefunded numeric(18,2),
    /// the accumulated refunded total the refund path maintains. Generated
    /// with dotnet ef migrations add; the Up direction only widens and
    /// adds (no data loss).
    /// </summary>
    public partial class WidenOrderNumberAndAddAmountRefunded : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "OrderNumber",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(40)",
                oldMaxLength: 40);

            migrationBuilder.AddColumn<decimal>(
                name: "AmountRefunded",
                schema: "orders",
                table: "ORD_Orders",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AmountRefunded",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.AlterColumn<string>(
                name: "OrderNumber",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(40)",
                maxLength: 40,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(128)",
                oldMaxLength: 128);
        }
    }
}
