using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Deployer.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddStandInDeployments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "StandIn",
                table: "Deployments",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "StandIn",
                table: "Deployments");
        }
    }
}
