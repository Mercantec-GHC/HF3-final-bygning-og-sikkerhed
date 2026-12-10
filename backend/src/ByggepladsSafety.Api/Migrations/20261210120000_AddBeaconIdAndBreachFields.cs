using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ByggepladsSafety.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddBeaconIdAndBreachFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BeaconId",
                table: "Workers",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BeaconId",
                table: "Shifts",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BeaconId",
                table: "Incidents",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DurationSeconds",
                table: "Incidents",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EndedAt",
                table: "Incidents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "StartedAt",
                table: "Incidents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WorkerName",
                table: "Incidents",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Workers_BeaconId",
                table: "Workers",
                column: "BeaconId");

            migrationBuilder.CreateIndex(
                name: "IX_Shifts_BeaconId",
                table: "Shifts",
                column: "BeaconId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Workers_BeaconId",
                table: "Workers");

            migrationBuilder.DropIndex(
                name: "IX_Shifts_BeaconId",
                table: "Shifts");

            migrationBuilder.DropColumn(
                name: "BeaconId",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "BeaconId",
                table: "Shifts");

            migrationBuilder.DropColumn(
                name: "BeaconId",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "DurationSeconds",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "EndedAt",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "StartedAt",
                table: "Incidents");

            migrationBuilder.DropColumn(
                name: "WorkerName",
                table: "Incidents");
        }
    }
}
