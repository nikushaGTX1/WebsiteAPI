using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Website_API.Migrations
{
    /// <inheritdoc />
    public partial class PlaygroundRestaurantWalks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PlaygroundDistanceMinutes",
                table: "Apartments",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RestaurantDistanceMinutes",
                table: "Apartments",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PlaygroundDistanceMinutes",
                table: "Apartments");

            migrationBuilder.DropColumn(
                name: "RestaurantDistanceMinutes",
                table: "Apartments");
        }
    }
}
