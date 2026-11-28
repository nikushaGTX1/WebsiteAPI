using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Website_API.Migrations
{
    /// <inheritdoc />
    public partial class VelvenMatchBusStopEntertainment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "BusStopDistanceMinutes",
                table: "Apartments",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "EntertainmentDistanceMinutes",
                table: "Apartments",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BusStopDistanceMinutes",
                table: "Apartments");

            migrationBuilder.DropColumn(
                name: "EntertainmentDistanceMinutes",
                table: "Apartments");
        }
    }
}
