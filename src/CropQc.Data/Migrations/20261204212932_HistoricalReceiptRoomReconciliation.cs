using System;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CropQc.Data.Migrations
{
    /// <inheritdoc />
    public partial class HistoricalReceiptRoomReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReceiptFacilityCustodies",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1").Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OverrideId = table.Column<Guid>(type: MigrationProviderTypes.StoreType(migrationBuilder, "uniqueidentifier", "uuid"), nullable: false),
                    InventoryAdjustmentId = table.Column<long>(type: "bigint", nullable: false),
                    MovementId = table.Column<long>(type: "bigint", nullable: false),
                    Evidence = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(2000)", "character varying(2000)"), maxLength: 2000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReceiptFacilityCustodies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReceiptFacilityCustodies_ReceiptInventoryOverrides_OverrideId",
                        column: x => x.OverrideId,
                        principalTable: "ReceiptInventoryOverrides",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReceiptFacilityCustodies_RoomInventoryAdjustments_InventoryAdjustmentId",
                        column: x => x.InventoryAdjustmentId,
                        principalTable: "RoomInventoryAdjustments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReceiptFacilityCustodies_TreatmentLineageMovements_MovementId",
                        column: x => x.MovementId,
                        principalTable: "TreatmentLineageMovements",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReceiptRoomQuantityReconciliations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: MigrationProviderTypes.StoreType(migrationBuilder, "uniqueidentifier", "uuid"), nullable: false),
                    OriginalAdjustmentId = table.Column<long>(type: "bigint", nullable: false),
                    CompensationAdjustmentId = table.Column<long>(type: "bigint", nullable: false),
                    AppliedAdjustmentId = table.Column<long>(type: "bigint", nullable: false),
                    Evidence = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(2000)", "character varying(2000)"), maxLength: 2000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReceiptRoomQuantityReconciliations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReceiptRoomQuantityReconciliations_ReceiptInventoryOverrides_Id",
                        column: x => x.Id,
                        principalTable: "ReceiptInventoryOverrides",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReceiptRoomReconciliation_Applied",
                        column: x => x.AppliedAdjustmentId,
                        principalTable: "RoomInventoryAdjustments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReceiptRoomReconciliation_Compensation",
                        column: x => x.CompensationAdjustmentId,
                        principalTable: "RoomInventoryAdjustments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReceiptRoomReconciliation_Original",
                        column: x => x.OriginalAdjustmentId,
                        principalTable: "RoomInventoryAdjustments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReceiptFacilityPlacements",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1").Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CustodyId = table.Column<long>(type: "bigint", nullable: false),
                    OverrideId = table.Column<Guid>(type: MigrationProviderTypes.StoreType(migrationBuilder, "uniqueidentifier", "uuid"), nullable: false),
                    InventoryAdjustmentId = table.Column<long>(type: "bigint", nullable: false),
                    MovementId = table.Column<long>(type: "bigint", nullable: false),
                    Evidence = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(2000)", "character varying(2000)"), maxLength: 2000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReceiptFacilityPlacements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReceiptFacilityPlacements_ReceiptFacilityCustodies_CustodyId",
                        column: x => x.CustodyId,
                        principalTable: "ReceiptFacilityCustodies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReceiptFacilityPlacements_ReceiptInventoryOverrides_OverrideId",
                        column: x => x.OverrideId,
                        principalTable: "ReceiptInventoryOverrides",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReceiptFacilityPlacements_RoomInventoryAdjustments_InventoryAdjustmentId",
                        column: x => x.InventoryAdjustmentId,
                        principalTable: "RoomInventoryAdjustments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReceiptFacilityPlacements_TreatmentLineageMovements_MovementId",
                        column: x => x.MovementId,
                        principalTable: "TreatmentLineageMovements",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptFacilityCustodies_InventoryAdjustmentId",
                table: "ReceiptFacilityCustodies",
                column: "InventoryAdjustmentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptFacilityCustodies_MovementId",
                table: "ReceiptFacilityCustodies",
                column: "MovementId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptFacilityCustodies_OverrideId",
                table: "ReceiptFacilityCustodies",
                column: "OverrideId");

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptFacilityPlacements_CustodyId_OverrideId",
                table: "ReceiptFacilityPlacements",
                columns: new[] { "CustodyId", "OverrideId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptFacilityPlacements_InventoryAdjustmentId",
                table: "ReceiptFacilityPlacements",
                column: "InventoryAdjustmentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptFacilityPlacements_MovementId",
                table: "ReceiptFacilityPlacements",
                column: "MovementId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptFacilityPlacements_OverrideId",
                table: "ReceiptFacilityPlacements",
                column: "OverrideId");

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptRoomQuantityReconciliations_AppliedAdjustmentId",
                table: "ReceiptRoomQuantityReconciliations",
                column: "AppliedAdjustmentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptRoomQuantityReconciliations_CompensationAdjustmentId",
                table: "ReceiptRoomQuantityReconciliations",
                column: "CompensationAdjustmentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptRoomQuantityReconciliations_OriginalAdjustmentId",
                table: "ReceiptRoomQuantityReconciliations",
                column: "OriginalAdjustmentId",
                unique: true);
            if (migrationBuilder.ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                migrationBuilder.Sql("""
                    CREATE FUNCTION cropqc_require_room_reconciliation_writer() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN
                      IF (TG_TABLE_NAME IN ('ReceiptRoomQuantityReconciliations', 'ReceiptFacilityCustodies', 'ReceiptFacilityPlacements')
                          OR EXISTS (SELECT 1 FROM "ReceiptRoomQuantityReconciliations") OR EXISTS (SELECT 1 FROM "ReceiptFacilityCustodies"))
                         AND current_setting('cropqc.room_reconciliation_writer', true) IS DISTINCT FROM 'historical-receipt-v1' THEN
                        RAISE EXCEPTION 'Historical receipt reconciliation exists: use a compatible canonical writer. Unsafe application downgrade blocked.';
                      END IF;
                      IF TG_OP = 'DELETE' THEN RETURN OLD; ELSE RETURN NEW; END IF;
                    END $$;
                    CREATE FUNCTION cropqc_preserve_room_reconciliation() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN
                      RAISE EXCEPTION 'Receipt room reconciliation evidence is immutable; preserve original relationships.';
                    END $$;
                    """);
                foreach (var table in WriterTables)
                    migrationBuilder.Sql($"CREATE TRIGGER room_reconciliation_writer_fence BEFORE INSERT OR UPDATE OR DELETE ON \"{table}\" FOR EACH ROW EXECUTE FUNCTION cropqc_require_room_reconciliation_writer();");
                foreach (var table in EvidenceTables)
                    migrationBuilder.Sql($"CREATE TRIGGER room_reconciliation_immutable BEFORE UPDATE OR DELETE ON \"{table}\" FOR EACH ROW EXECUTE FUNCTION cropqc_preserve_room_reconciliation();");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(MigrationProviderTypes.Sql(migrationBuilder,
                "IF EXISTS (SELECT 1 FROM [ReceiptRoomQuantityReconciliations]) OR EXISTS (SELECT 1 FROM [ReceiptFacilityCustodies]) THROW 51000, 'Retain historical receipt reconciliation schema after use.', 1;",
                "DO $$ BEGIN IF EXISTS (SELECT 1 FROM \"ReceiptRoomQuantityReconciliations\") OR EXISTS (SELECT 1 FROM \"ReceiptFacilityCustodies\") THEN RAISE EXCEPTION 'Retain historical receipt reconciliation schema after use.'; END IF; END $$;"));
            if (migrationBuilder.ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                foreach (var table in WriterTables) migrationBuilder.Sql($"DROP TRIGGER room_reconciliation_writer_fence ON \"{table}\";");
                foreach (var table in EvidenceTables) migrationBuilder.Sql($"DROP TRIGGER room_reconciliation_immutable ON \"{table}\";");
                migrationBuilder.Sql("DROP FUNCTION cropqc_require_room_reconciliation_writer(); DROP FUNCTION cropqc_preserve_room_reconciliation();");
            }
            migrationBuilder.DropTable(
                name: "ReceiptFacilityPlacements");

            migrationBuilder.DropTable(
                name: "ReceiptRoomQuantityReconciliations");

            migrationBuilder.DropTable(
                name: "ReceiptFacilityCustodies");
        }

        private static readonly string[] EvidenceTables = ["ReceiptRoomQuantityReconciliations", "ReceiptFacilityCustodies", "ReceiptFacilityPlacements"];
        private static readonly string[] WriterTables = ["RoomInventoryAdjustments", "TreatmentLineageSegments", "TreatmentLineageMovements",
            "RoomTreatmentApplications", "Receipts", "ReceiptRoomQuantityReconciliations", "ReceiptFacilityCustodies", "ReceiptFacilityPlacements"];
    }
}
