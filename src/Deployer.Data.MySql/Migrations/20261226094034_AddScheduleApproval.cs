using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Deployer.Data.MySql.Migrations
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
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScheduleApprovedBy",
                table: "Operations",
                type: "varchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScheduleApprovedJson",
                table: "Operations",
                type: "longtext",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SchedulePending",
                table: "Operations",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "ScheduleRequestedAt",
                table: "Operations",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScheduleRequestedBy",
                table: "Operations",
                type: "varchar(200)",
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
