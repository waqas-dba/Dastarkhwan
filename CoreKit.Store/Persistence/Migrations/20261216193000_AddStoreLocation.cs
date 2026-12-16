using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// Store primary location (map editor, 2026-12-16): nullable
    /// Latitude numeric(8,6) / Longitude numeric(9,6) on STO_Stores —
    /// the main store's ONE pin, mirroring the branch marker columns
    /// and their paired/range check constraints (CAST form, the
    /// provider-safe house shape). No backfill: existing stores read
    /// null/null (not placed yet) until the owner drops the pin; branch
    /// pins are NOT copied up (the store pin is its own fact). No new
    /// table, so no RLS inventory change — STO_Stores is already
    /// policied and the columns inherit it. Owner-applied; the SQL is
    /// idempotent (IF NOT EXISTS / guarded constraint adds) so a
    /// manual re-run after a partial apply is safe.
    /// </summary>
    public partial class AddStoreLocation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Stores\" ADD COLUMN IF NOT EXISTS \"Latitude\" numeric(8,6);");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Stores\" ADD COLUMN IF NOT EXISTS \"Longitude\" numeric(9,6);");
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conname = 'CK_STO_Stores_CoordinatesPaired'
                     AND conrelid = 'store.""STO_Stores""'::regclass) THEN
        ALTER TABLE store.""STO_Stores""
            ADD CONSTRAINT ""CK_STO_Stores_CoordinatesPaired""
            CHECK ((""Latitude"" IS NULL AND ""Longitude"" IS NULL)
                OR (""Latitude"" IS NOT NULL AND ""Longitude"" IS NOT NULL));
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conname = 'CK_STO_Stores_LatitudeRange'
                     AND conrelid = 'store.""STO_Stores""'::regclass) THEN
        ALTER TABLE store.""STO_Stores""
            ADD CONSTRAINT ""CK_STO_Stores_LatitudeRange""
            CHECK (""Latitude"" IS NULL
                OR (CAST(""Latitude"" AS NUMERIC) >= -90
                    AND CAST(""Latitude"" AS NUMERIC) <= 90));
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conname = 'CK_STO_Stores_LongitudeRange'
                     AND conrelid = 'store.""STO_Stores""'::regclass) THEN
        ALTER TABLE store.""STO_Stores""
            ADD CONSTRAINT ""CK_STO_Stores_LongitudeRange""
            CHECK (""Longitude"" IS NULL
                OR (CAST(""Longitude"" AS NUMERIC) >= -180
                    AND CAST(""Longitude"" AS NUMERIC) <= 180));
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Stores\" DROP CONSTRAINT IF EXISTS \"CK_STO_Stores_LongitudeRange\";");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Stores\" DROP CONSTRAINT IF EXISTS \"CK_STO_Stores_LatitudeRange\";");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Stores\" DROP CONSTRAINT IF EXISTS \"CK_STO_Stores_CoordinatesPaired\";");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Stores\" DROP COLUMN IF EXISTS \"Longitude\";");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Stores\" DROP COLUMN IF EXISTS \"Latitude\";");
        }
    }
}
