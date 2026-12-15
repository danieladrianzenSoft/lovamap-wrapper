using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WrapperApi.Migrations
{
    /// <inheritdoc />
    public partial class AddSegmentationMethod : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SegmentationMethod",
                table: "Jobs",
                type: "text",
                nullable: true);

            // All segmentation jobs so far (JobType 3) were run with Gong's code
            migrationBuilder.Sql("""UPDATE "Jobs" SET "SegmentationMethod" = 'gong' WHERE "JobType" = 3;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SegmentationMethod",
                table: "Jobs");
        }
    }
}
