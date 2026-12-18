using System;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CropQc.Data.Migrations
{
    /// <inheritdoc />
    public partial class OperationalExceptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OperationalExceptions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: MigrationProviderTypes.StoreType(migrationBuilder, "uniqueidentifier", "uuid"), nullable: false),
                    RootHash = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(450)", "text"), nullable: false),
                    Domain = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(max)", "text"), nullable: false),
                    Code = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(max)", "text"), nullable: false),
                    Severity = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(max)", "text"), nullable: false),
                    WarehouseId = table.Column<int>(type: MigrationProviderTypes.StoreType(migrationBuilder, "int", "integer"), nullable: true),
                    Cause = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(max)", "text"), nullable: false),
                    Impact = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(max)", "text"), nullable: false),
                    Recommendation = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(max)", "text"), nullable: false),
                    FirstSeen = table.Column<DateTimeOffset>(type: MigrationProviderTypes.StoreType(migrationBuilder, "datetimeoffset", "timestamp with time zone"), nullable: false),
                    LastSeen = table.Column<DateTimeOffset>(type: MigrationProviderTypes.StoreType(migrationBuilder, "datetimeoffset", "timestamp with time zone"), nullable: false),
                    Occurrences = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(450)", "text"), nullable: false),
                    AssignedUserId = table.Column<int>(type: MigrationProviderTypes.StoreType(migrationBuilder, "int", "integer"), nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperationalExceptions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ExceptionEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1").Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ExceptionId = table.Column<Guid>(type: MigrationProviderTypes.StoreType(migrationBuilder, "uniqueidentifier", "uuid"), nullable: false),
                    Kind = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(450)", "text"), nullable: false),
                    EventKey = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(450)", "text"), nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: MigrationProviderTypes.StoreType(migrationBuilder, "datetimeoffset", "timestamp with time zone"), nullable: false),
                    ActorId = table.Column<int>(type: MigrationProviderTypes.StoreType(migrationBuilder, "int", "integer"), nullable: true),
                    EvidenceJson = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(max)", "text"), nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExceptionEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ExceptionEvents_OperationalExceptions_ExceptionId",
                        column: x => x.ExceptionId,
                        principalTable: "OperationalExceptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ExceptionLinks",
                columns: table => new
                {
                    ExceptionId = table.Column<Guid>(type: MigrationProviderTypes.StoreType(migrationBuilder, "uniqueidentifier", "uuid"), nullable: false),
                    Kind = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(450)", "text"), nullable: false),
                    RecordKey = table.Column<string>(type: MigrationProviderTypes.StoreType(migrationBuilder, "nvarchar(450)", "text"), nullable: false),
                    WarehouseId = table.Column<int>(type: MigrationProviderTypes.StoreType(migrationBuilder, "int", "integer"), nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExceptionLinks", x => new { x.ExceptionId, x.Kind, x.RecordKey });
                    table.ForeignKey(
                        name: "FK_ExceptionLinks_OperationalExceptions_ExceptionId",
                        column: x => x.ExceptionId,
                        principalTable: "OperationalExceptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ExceptionEvents_ExceptionId_Kind_EventKey",
                table: "ExceptionEvents",
                columns: new[] { "ExceptionId", "Kind", "EventKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExceptionLinks_Kind_RecordKey",
                table: "ExceptionLinks",
                columns: new[] { "Kind", "RecordKey" });

            migrationBuilder.CreateIndex(
                name: "IX_OperationalExceptions_RootHash",
                table: "OperationalExceptions",
                column: "RootHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OperationalExceptions_Status_WarehouseId_LastSeen",
                table: "OperationalExceptions",
                columns: new[] { "Status", "WarehouseId", "LastSeen" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new InvalidOperationException("Retain operational exception history during application rollback.");
        }
    }
}
