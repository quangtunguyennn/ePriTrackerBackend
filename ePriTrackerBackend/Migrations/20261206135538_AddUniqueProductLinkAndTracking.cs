using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ePriTrackerBackend.Migrations
{
    /// <inheritdoc />
    public partial class AddUniqueProductLinkAndTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Duplicates created before these unique indexes (simultaneous adds of the same link, double clicks) are merged first,
            // otherwise the indexes cannot be created. Products: the oldest row of each link is kept and the rows of the copies
            // are moved to it. Then duplicate tracking rows (same user + product) are removed and every counter is recounted.
            migrationBuilder.Sql(@"
CREATE TABLE #DuplicateProduct (DuplicateId uniqueidentifier PRIMARY KEY, KeepId uniqueidentifier NOT NULL);

INSERT INTO #DuplicateProduct (DuplicateId, KeepId)
SELECT ProductId, KeepId FROM (
    SELECT ProductId,
           FIRST_VALUE(ProductId) OVER (PARTITION BY ProductLink ORDER BY AddedAt, ProductId) AS KeepId
    FROM Product) p
WHERE ProductId <> KeepId;

-- Tracking rows: a user who already tracks the kept product loses the copy's row, the others are moved
DELETE i FROM Item i JOIN #DuplicateProduct d ON i.ProductId = d.DuplicateId
WHERE EXISTS (SELECT 1 FROM Item k WHERE k.ProductId = d.KeepId AND k.UserId = i.UserId);
UPDATE i SET ProductId = d.KeepId FROM Item i JOIN #DuplicateProduct d ON i.ProductId = d.DuplicateId;

UPDATE h SET ProductId = d.KeepId FROM PriceHistory h JOIN #DuplicateProduct d ON h.ProductId = d.DuplicateId;
UPDATE n SET ProductId = d.KeepId FROM Notification n JOIN #DuplicateProduct d ON n.ProductId = d.DuplicateId;

DELETE ep FROM EventProduct ep JOIN #DuplicateProduct d ON ep.ProductId = d.DuplicateId
WHERE EXISTS (SELECT 1 FROM EventProduct k WHERE k.ProductId = d.KeepId AND k.EventId = ep.EventId);
UPDATE ep SET ProductId = d.KeepId FROM EventProduct ep JOIN #DuplicateProduct d ON ep.ProductId = d.DuplicateId;

-- Suggestions of the copies are dropped (the kept product has or recomputes its own)
DELETE s FROM SuggestionProduct s JOIN #DuplicateProduct d ON s.ProductId = d.DuplicateId;

DELETE p FROM Product p JOIN #DuplicateProduct d ON p.ProductId = d.DuplicateId;
DROP TABLE #DuplicateProduct;

-- Same user tracking the same product twice (double click): keep one row
WITH Ranked AS (
    SELECT ROW_NUMBER() OVER (PARTITION BY UserId, ProductId ORDER BY ItemId) AS RowNumber FROM Item)
DELETE FROM Ranked WHERE RowNumber > 1;

-- Counters drifted by lost updates (old read-add-write code) are corrected
UPDATE p SET ActiveTrackersCount = (SELECT COUNT(*) FROM Item i WHERE i.ProductId = p.ProductId) FROM Product p;
");

            // Replaced by the unique (UserId, ProductId) index; older databases were created without it → drop only if present
            migrationBuilder.Sql("IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Item_UserId' AND object_id = OBJECT_ID('Item')) DROP INDEX IX_Item_UserId ON Item;");

            migrationBuilder.AlterColumn<string>(
                name: "ProductLink",
                table: "Product",
                type: "nvarchar(800)",
                maxLength: 800,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)");

            migrationBuilder.CreateIndex(
                name: "IX_Product_ProductLink",
                table: "Product",
                column: "ProductLink",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Item_UserId_ProductId",
                table: "Item",
                columns: new[] { "UserId", "ProductId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Product_ProductLink",
                table: "Product");

            migrationBuilder.DropIndex(
                name: "IX_Item_UserId_ProductId",
                table: "Item");

            migrationBuilder.AlterColumn<string>(
                name: "ProductLink",
                table: "Product",
                type: "nvarchar(max)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(800)",
                oldMaxLength: 800);

            migrationBuilder.CreateIndex(
                name: "IX_Item_UserId",
                table: "Item",
                column: "UserId");
        }
    }
}
