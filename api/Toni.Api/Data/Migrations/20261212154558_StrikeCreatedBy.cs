using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Toni.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class StrikeCreatedBy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CreatedBy",
                table: "Strikes",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Strikes_CreatedBy",
                table: "Strikes",
                column: "CreatedBy");

            migrationBuilder.AddForeignKey(
                name: "FK_Strikes_People_CreatedBy",
                table: "Strikes",
                column: "CreatedBy",
                principalTable: "People",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            // Strikes from a vote: whoever proposed it. Old direct strikes stay unknown.
            migrationBuilder.Sql("""
                UPDATE "Strikes" s SET "CreatedBy" = v."CreatedBy"
                FROM "Votes" v
                WHERE s."Source" = 'abstimmung' AND v."Status" = 'angenommen'
                  AND s."PersonId" = v."PersonId" AND s."PeriodId" = v."PeriodId" AND s."Reason" = v."Reason";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Strikes_People_CreatedBy",
                table: "Strikes");

            migrationBuilder.DropIndex(
                name: "IX_Strikes_CreatedBy",
                table: "Strikes");

            migrationBuilder.DropColumn(
                name: "CreatedBy",
                table: "Strikes");
        }
    }
}
