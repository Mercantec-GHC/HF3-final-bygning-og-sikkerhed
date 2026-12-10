using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ByggepladsSafety.Api.Migrations
{
    /// <inheritdoc />
    public partial class newfunnytables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Incidents_Shift_ShiftId",
                table: "Incidents");

            migrationBuilder.DropForeignKey(
                name: "FK_Incidents_Worker_WorkerId",
                table: "Incidents");

            migrationBuilder.DropForeignKey(
                name: "FK_Shift_Worker_WorkerId",
                table: "Shift");

            migrationBuilder.DropIndex(
                name: "IX_Incidents_ShiftId",
                table: "Incidents");

            migrationBuilder.DropPrimaryKey(
                name: "PK_Worker",
                table: "Worker");

            migrationBuilder.DropPrimaryKey(
                name: "PK_Shift",
                table: "Shift");

            migrationBuilder.DropColumn(
                name: "ShiftId",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "Age",
                table: "Worker");

            migrationBuilder.DropColumn(
                name: "FirstName",
                table: "Worker");

            migrationBuilder.RenameTable(
                name: "Worker",
                newName: "Workers");

            migrationBuilder.RenameTable(
                name: "Shift",
                newName: "Shifts");

            migrationBuilder.RenameColumn(
                name: "LastName",
                table: "Workers",
                newName: "PushSubscriptionJson");

            migrationBuilder.RenameIndex(
                name: "IX_Shift_WorkerId",
                table: "Shifts",
                newName: "IX_Shifts_WorkerId");

            // WorkerId and the key columns were integer identity columns in the previous
            // model. PostgreSQL cannot implicitly cast an integer to uuid. The mapping below
            // keeps the old integer value in the last 48 bits of the UUID, so every foreign
            // key receives the same UUID as its corresponding Worker row.
            migrationBuilder.Sql("""
                ALTER TABLE "Incidents"
                    ALTER COLUMN "WorkerId" DROP DEFAULT;
                ALTER TABLE "Incidents"
                    ALTER COLUMN "WorkerId" TYPE uuid
                    USING CASE
                        WHEN "WorkerId" IS NULL THEN NULL
                        ELSE ('00000000-0000-0000-0000-' || lpad(to_hex("WorkerId"), 12, '0'))::uuid
                    END;
                ALTER TABLE "Incidents"
                    ALTER COLUMN "WorkerId" DROP NOT NULL;
                ALTER TABLE "Incidents"
                    ALTER COLUMN "Id" DROP IDENTITY IF EXISTS;
                ALTER TABLE "Incidents"
                    ALTER COLUMN "Id" TYPE uuid
                    USING ('00000000-0000-0000-0000-' || lpad(to_hex("Id"), 12, '0'))::uuid;
                """);

            migrationBuilder.AddColumn<string>(
                name: "AckSource",
                table: "Incidents",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AcknowledgedAt",
                table: "Incidents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BleUuid",
                table: "Incidents",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CreatedAt",
                table: "Incidents",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "CURRENT_TIMESTAMP");

            migrationBuilder.AddColumn<string>(
                name: "DeviceId",
                table: "Incidents",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "EventType",
                table: "Incidents",
                type: "character varying(50)",
                maxLength: 50,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<double>(
                name: "Humidity",
                table: "Incidents",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReactionTimeSeconds",
                table: "Incidents",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RssiValue",
                table: "Incidents",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Status",
                table: "Incidents",
                type: "character varying(30)",
                maxLength: 30,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<double>(
                name: "Temperature",
                table: "Incidents",
                type: "double precision",
                nullable: true);

            migrationBuilder.Sql("""
                ALTER TABLE "Workers"
                    ALTER COLUMN "Id" DROP IDENTITY IF EXISTS;
                ALTER TABLE "Workers"
                    ALTER COLUMN "Id" TYPE uuid
                    USING ('00000000-0000-0000-0000-' || lpad(to_hex("Id"), 12, '0'))::uuid;
                """);

            migrationBuilder.AddColumn<string>(
                name: "BleBeaconUuid",
                table: "Workers",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "FullName",
                table: "Workers",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.Sql("""
                ALTER TABLE "Shifts"
                    ALTER COLUMN "WorkerId" DROP DEFAULT;
                ALTER TABLE "Shifts"
                    ALTER COLUMN "WorkerId" TYPE uuid
                    USING ('00000000-0000-0000-0000-' || lpad(to_hex("WorkerId"), 12, '0'))::uuid;
                ALTER TABLE "Shifts"
                    ALTER COLUMN "Id" DROP IDENTITY IF EXISTS;
                ALTER TABLE "Shifts"
                    ALTER COLUMN "Id" TYPE uuid
                    USING ('00000000-0000-0000-0000-' || lpad(to_hex("Id"), 12, '0'))::uuid;
                """);

            migrationBuilder.AddPrimaryKey(
                name: "PK_Workers",
                table: "Workers",
                column: "Id");

            migrationBuilder.AddPrimaryKey(
                name: "PK_Shifts",
                table: "Shifts",
                column: "Id");

            migrationBuilder.CreateTable(
                name: "DeviceStates",
                columns: table => new
                {
                    DeviceId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ZoneState = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    AlarmActive = table.Column<bool>(type: "boolean", nullable: false),
                    PendingCommand = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    LastTemperature = table.Column<double>(type: "double precision", nullable: true),
                    LastHumidity = table.Column<double>(type: "double precision", nullable: true),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    IsOnline = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeviceStates", x => x.DeviceId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Workers_BleBeaconUuid",
                table: "Workers",
                column: "BleBeaconUuid",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Incidents_Workers_WorkerId",
                table: "Incidents",
                column: "WorkerId",
                principalTable: "Workers",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Shifts_Workers_WorkerId",
                table: "Shifts",
                column: "WorkerId",
                principalTable: "Workers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Incidents_Workers_WorkerId",
                table: "Incidents");

            migrationBuilder.DropForeignKey(
                name: "FK_Shifts_Workers_WorkerId",
                table: "Shifts");

            migrationBuilder.DropTable(
                name: "DeviceStates");

            migrationBuilder.DropPrimaryKey(
                name: "PK_Workers",
                table: "Workers");

            migrationBuilder.DropIndex(
                name: "IX_Workers_BleBeaconUuid",
                table: "Workers");

            migrationBuilder.DropPrimaryKey(
                name: "PK_Shifts",
                table: "Shifts");

            migrationBuilder.DropColumn(
                name: "AckSource",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "AcknowledgedAt",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "BleUuid",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "CreatedAt",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "DeviceId",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "EventType",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "Humidity",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "ReactionTimeSeconds",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "RssiValue",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "Temperature",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "BleBeaconUuid",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "FullName",
                table: "Workers");

            migrationBuilder.RenameTable(
                name: "Workers",
                newName: "Worker");

            migrationBuilder.RenameTable(
                name: "Shifts",
                newName: "Shift");

            migrationBuilder.RenameColumn(
                name: "PushSubscriptionJson",
                table: "Worker",
                newName: "LastName");

            migrationBuilder.RenameIndex(
                name: "IX_Shifts_WorkerId",
                table: "Shift",
                newName: "IX_Shift_WorkerId");

            migrationBuilder.AlterColumn<int>(
                name: "WorkerId",
                table: "Incidents",
                type: "integer",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "Id",
                table: "Incidents",
                type: "integer",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid")
                .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);

            migrationBuilder.AddColumn<int>(
                name: "ShiftId",
                table: "Incidents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AlterColumn<int>(
                name: "Id",
                table: "Worker",
                type: "integer",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid")
                .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);

            migrationBuilder.AddColumn<int>(
                name: "Age",
                table: "Worker",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FirstName",
                table: "Worker",
                type: "text",
                nullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "WorkerId",
                table: "Shift",
                type: "integer",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AlterColumn<int>(
                name: "Id",
                table: "Shift",
                type: "integer",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid")
                .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);

            migrationBuilder.AddPrimaryKey(
                name: "PK_Worker",
                table: "Worker",
                column: "Id");

            migrationBuilder.AddPrimaryKey(
                name: "PK_Shift",
                table: "Shift",
                column: "Id");

            migrationBuilder.CreateIndex(
                name: "IX_Incidents_ShiftId",
                table: "Incidents",
                column: "ShiftId");

            migrationBuilder.AddForeignKey(
                name: "FK_Incidents_Shift_ShiftId",
                table: "Incidents",
                column: "ShiftId",
                principalTable: "Shift",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Incidents_Worker_WorkerId",
                table: "Incidents",
                column: "WorkerId",
                principalTable: "Worker",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Shift_Worker_WorkerId",
                table: "Shift",
                column: "WorkerId",
                principalTable: "Worker",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
