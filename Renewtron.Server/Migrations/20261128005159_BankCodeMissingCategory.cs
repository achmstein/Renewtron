using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Renewtron.Migrations
{
    /// <inheritdoc />
    public partial class BankCodeMissingCategory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // "No OTP SMS received" was filed as a card decline (its text says the bank "may have
            // declined" it). It is its own reason now: the bank's code never reached Renewtron.
            migrationBuilder.Sql("""
                UPDATE RenewalRequests SET ErrorCategory = 'BankCodeMissing'
                WHERE Status = 3 AND ErrorCategory = 'CardDeclined'
                  AND FailedAtStep = 'Process Payment' AND ErrorMessage LIKE '%Failed to retrieve OTP%'
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE RenewalRequests SET ErrorCategory = 'CardDeclined' WHERE ErrorCategory = 'BankCodeMissing'");
        }
    }
}
