using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ledger.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTransferProcedure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE OR ALTER PROCEDURE dbo.usp_Transfer
                    @TransferId     uniqueidentifier,
                    @FromAccountId  uniqueidentifier,
                    @ToAccountId    uniqueidentifier,
                    @Amount         decimal(19,4),
                    @InitiatedBy    nvarchar(450),
                    @IdempotencyKey nvarchar(100),
                    @Reference      nvarchar(140),
                    @Now            datetime2
                AS
                BEGIN
                    SET NOCOUNT ON;
                    SET XACT_ABORT ON;  -- any error rolls the whole transaction back

                    DECLARE @FromBalance decimal(19,4), @FromCurrency char(3), @FromIsSystem bit,
                            @ToBalance   decimal(19,4), @ToCurrency   char(3);

                    BEGIN TRANSACTION;

                    -- Lock both rows, smaller id first, so opposite transfers queue instead of deadlocking.
                    IF @FromAccountId < @ToAccountId
                    BEGIN
                        SELECT @FromBalance = Balance, @FromCurrency = Currency, @FromIsSystem = IsSystem
                          FROM dbo.Accounts WITH (UPDLOCK, ROWLOCK) WHERE Id = @FromAccountId;
                        SELECT @ToBalance = Balance, @ToCurrency = Currency
                          FROM dbo.Accounts WITH (UPDLOCK, ROWLOCK) WHERE Id = @ToAccountId;
                    END
                    ELSE
                    BEGIN
                        SELECT @ToBalance = Balance, @ToCurrency = Currency
                          FROM dbo.Accounts WITH (UPDLOCK, ROWLOCK) WHERE Id = @ToAccountId;
                        SELECT @FromBalance = Balance, @FromCurrency = Currency, @FromIsSystem = IsSystem
                          FROM dbo.Accounts WITH (UPDLOCK, ROWLOCK) WHERE Id = @FromAccountId;
                    END

                    IF @FromCurrency IS NULL OR @ToCurrency IS NULL THROW 50404, 'account_not_found', 1;
                    IF @FromCurrency <> @ToCurrency                 THROW 50001, 'currency_mismatch', 1;
                    IF @FromIsSystem = 0 AND @FromBalance < @Amount THROW 50002, 'insufficient_funds', 1;

                    UPDATE dbo.Accounts SET Balance = Balance - @Amount WHERE Id = @FromAccountId;
                    UPDATE dbo.Accounts SET Balance = Balance + @Amount WHERE Id = @ToAccountId;

                    INSERT dbo.Transfers (Id, FromAccountId, ToAccountId, Amount, Currency, InitiatedBy, IdempotencyKey, Reference, CreatedAt)
                    VALUES (@TransferId, @FromAccountId, @ToAccountId, @Amount, @FromCurrency, @InitiatedBy, @IdempotencyKey, @Reference, @Now);

                    INSERT dbo.LedgerEntries (TransferId, AccountId, Amount, BalanceAfter, CreatedAt)
                    VALUES (@TransferId, @FromAccountId, -@Amount, @FromBalance - @Amount, @Now),
                           (@TransferId, @ToAccountId,    @Amount, @ToBalance   + @Amount, @Now);

                    COMMIT TRANSACTION;

                    SELECT @FromCurrency;
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS dbo.usp_Transfer");
        }
    }
}
