using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.SepaInstantQr.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddStoreWebhooks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SepaStoreWebhooks",
                schema: "BTCPayServer.Plugins.SepaInstantQr",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Backend = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExternalWebhookId = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SepaStoreWebhooks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SepaStoreWebhooks_Backend_TokenHash",
                schema: "BTCPayServer.Plugins.SepaInstantQr",
                table: "SepaStoreWebhooks",
                columns: new[] { "Backend", "TokenHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SepaStoreWebhooks_StoreId_Backend",
                schema: "BTCPayServer.Plugins.SepaInstantQr",
                table: "SepaStoreWebhooks",
                columns: new[] { "StoreId", "Backend" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SepaStoreWebhooks",
                schema: "BTCPayServer.Plugins.SepaInstantQr");
        }
    }
}
