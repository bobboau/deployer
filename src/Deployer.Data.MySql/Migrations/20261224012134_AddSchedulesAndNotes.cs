using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Deployer.Data.MySql.Migrations
{
    /// <inheritdoc />
    public partial class AddSchedulesAndNotes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Notes",
                table: "Projects",
                type: "longtext",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NextRunAt",
                table: "Operations",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Notes",
                table: "Operations",
                type: "longtext",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScheduleJson",
                table: "Operations",
                type: "longtext",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Operations_NextRunAt",
                table: "Operations",
                column: "NextRunAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Operations_NextRunAt",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "Notes",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "NextRunAt",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "Notes",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "ScheduleJson",
                table: "Operations");
        }
    }
}
