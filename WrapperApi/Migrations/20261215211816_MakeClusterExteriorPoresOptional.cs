using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WrapperApi.Migrations
{
    /// <inheritdoc />
    public partial class MakeClusterExteriorPoresOptional : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<bool>(
                name: "ClusterExteriorPores",
                table: "Jobs",
                type: "boolean",
                nullable: true,
                oldClrType: typeof(bool),
                oldType: "boolean");

            // The previous migration filled every existing row with false, but those jobs ran
            // before the option existed, with LOVAMAP's own default. Later rows are kept: there,
            // false can mean clustering really was turned off.
            migrationBuilder.Sql("""
                UPDATE "Jobs" SET "ClusterExteriorPores" = NULL
                WHERE "ClusterExteriorPores" = FALSE
                  AND ("JobType" <> 1 OR "SubmittedAt" < TIMESTAMPTZ '2026-11-20 06:29:54+00');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<bool>(
                name: "ClusterExteriorPores",
                table: "Jobs",
                type: "boolean",
                nullable: false,
                defaultValue: false,
                oldClrType: typeof(bool),
                oldType: "boolean",
                oldNullable: true);
        }
    }
}
