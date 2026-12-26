using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Deployer.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduleApproval : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ScheduleApprovedAt",
                table: "Operations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScheduleApprovedBy",
                table: "Operations",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScheduleApprovedJson",
                table: "Operations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SchedulePending",
                table: "Operations",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "ScheduleRequestedAt",
                table: "Operations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScheduleRequestedBy",
                table: "Operations",
                type: "TEXT",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ScheduleApprovedAt",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "ScheduleApprovedBy",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "ScheduleApprovedJson",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "SchedulePending",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "ScheduleRequestedAt",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "ScheduleRequestedBy",
                table: "Operations");
        }
    }
}
