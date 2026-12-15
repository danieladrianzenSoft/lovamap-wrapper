using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace WrapperApi.Migrations
{
    /// <inheritdoc />
    public partial class AddBiomatchaJobsAndComputeQuota : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CancelRequestedAt",
                table: "Jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ComputeDetails",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ComputeRequested",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ComputeResolved",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "Coverage",
                table: "Jobs",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EndUserId",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InputSha256",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ModalCallId",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ModalJobId",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ModalSubmitAttemptedAt",
                table: "Jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ObjectCount",
                table: "Jobs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<List<string>>(
                name: "OutputFiles",
                table: "Jobs",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "Purity",
                table: "Jobs",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<List<string>>(
                name: "Warnings",
                table: "Jobs",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CanActForUsers",
                table: "Clients",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "ComputeQuotas",
                columns: table => new
                {
                    AccountKey = table.Column<string>(type: "text", nullable: false),
                    MonthlyLimitSeconds = table.Column<int>(type: "integer", nullable: true),
                    Note = table.Column<string>(type: "text", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComputeQuotas", x => x.AccountKey);
                });

            migrationBuilder.CreateTable(
                name: "ComputeUsages",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AccountKey = table.Column<string>(type: "text", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: true),
                    ClientId = table.Column<int>(type: "integer", nullable: true),
                    EndUserId = table.Column<string>(type: "text", nullable: true),
                    JobId = table.Column<string>(type: "text", nullable: true),
                    ModalJobId = table.Column<string>(type: "text", nullable: false),
                    GpuType = table.Column<string>(type: "text", nullable: false),
                    ReservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EstimatedSeconds = table.Column<double>(type: "double precision", nullable: false),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ContainerSeconds = table.Column<double>(type: "double precision", nullable: true),
                    CountedSeconds = table.Column<double>(type: "double precision", nullable: true),
                    RefundedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RefundedBy = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComputeUsages", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_ModalJobId",
                table: "Jobs",
                column: "ModalJobId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ComputeUsages_AccountKey",
                table: "ComputeUsages",
                column: "AccountKey");

            migrationBuilder.CreateIndex(
                name: "IX_ComputeUsages_ModalJobId",
                table: "ComputeUsages",
                column: "ModalJobId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ComputeQuotas");

            migrationBuilder.DropTable(
                name: "ComputeUsages");

            migrationBuilder.DropIndex(
                name: "IX_Jobs_ModalJobId",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "CancelRequestedAt",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ComputeDetails",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ComputeRequested",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ComputeResolved",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "Coverage",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "EndUserId",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "InputSha256",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ModalCallId",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ModalJobId",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ModalSubmitAttemptedAt",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ObjectCount",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "OutputFiles",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "Purity",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "Warnings",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "CanActForUsers",
                table: "Clients");
        }
    }
}
