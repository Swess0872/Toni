using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Toni.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class VoteRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Count",
                table: "Votes",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EndsAt",
                table: "Votes",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            // Votes from before: 3 hours from their start, as for new ones.
            migrationBuilder.Sql("""UPDATE "Votes" SET "EndsAt" = "CreatedAt" + interval '3 hours';""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Count",
                table: "Votes");

            migrationBuilder.DropColumn(
                name: "EndsAt",
                table: "Votes");
        }
    }
}
