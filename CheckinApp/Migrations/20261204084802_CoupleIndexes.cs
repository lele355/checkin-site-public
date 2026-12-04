using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CheckinApp.Migrations
{
    /// <inheritdoc />
    public partial class CoupleIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PoopLogs_UserId",
                table: "PoopLogs");

            migrationBuilder.DropIndex(
                name: "IX_MoodLogs_UserId",
                table: "MoodLogs");

            migrationBuilder.DropIndex(
                name: "IX_CoupleQuestions_FromUserId",
                table: "CoupleQuestions");

            migrationBuilder.DropIndex(
                name: "IX_CoupleQuestions_ToUserId",
                table: "CoupleQuestions");

            migrationBuilder.CreateIndex(
                name: "IX_PoopLogs_UserId_At",
                table: "PoopLogs",
                columns: new[] { "UserId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_MoodLogs_UserId_Date",
                table: "MoodLogs",
                columns: new[] { "UserId", "Date" });

            migrationBuilder.CreateIndex(
                name: "IX_CoupleQuestions_FromUserId_CreatedAt",
                table: "CoupleQuestions",
                columns: new[] { "FromUserId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_CoupleQuestions_ToUserId_CreatedAt",
                table: "CoupleQuestions",
                columns: new[] { "ToUserId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_CoupleMonthlySummaries_Month_IsFinal",
                table: "CoupleMonthlySummaries",
                columns: new[] { "Month", "IsFinal" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PoopLogs_UserId_At",
                table: "PoopLogs");

            migrationBuilder.DropIndex(
                name: "IX_MoodLogs_UserId_Date",
                table: "MoodLogs");

            migrationBuilder.DropIndex(
                name: "IX_CoupleQuestions_FromUserId_CreatedAt",
                table: "CoupleQuestions");

            migrationBuilder.DropIndex(
                name: "IX_CoupleQuestions_ToUserId_CreatedAt",
                table: "CoupleQuestions");

            migrationBuilder.DropIndex(
                name: "IX_CoupleMonthlySummaries_Month_IsFinal",
                table: "CoupleMonthlySummaries");

            migrationBuilder.CreateIndex(
                name: "IX_PoopLogs_UserId",
                table: "PoopLogs",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_MoodLogs_UserId",
                table: "MoodLogs",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_CoupleQuestions_FromUserId",
                table: "CoupleQuestions",
                column: "FromUserId");

            migrationBuilder.CreateIndex(
                name: "IX_CoupleQuestions_ToUserId",
                table: "CoupleQuestions",
                column: "ToUserId");
        }
    }
}
