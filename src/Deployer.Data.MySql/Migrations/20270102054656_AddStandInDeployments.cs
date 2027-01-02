using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Deployer.Data.MySql.Migrations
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
                type: "tinyint(1)",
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
