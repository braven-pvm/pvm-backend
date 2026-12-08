using Microsoft.Extensions.Options;
using Pvm.Application.Banking;
using Pvm.Infrastructure.Investec;
using Pvm.Infrastructure.Nedbank;

namespace Pvm.Api.Features.Banking;

/// <summary>
/// Bank-statement import endpoints:
/// <list type="bullet">
///   <item><c>GET /api/banking/status</c> — how far each cash account is imported, and its
///   recent statements. The workbench shows this before anyone uploads, so the same days are
///   never imported twice.</item>
///   <item><c>POST /api/banking/import/nedbank/preview</c> — parse an uploaded Nedbank OFX file
///   and report what it would do. Writes nothing.</item>
///   <item><c>POST /api/banking/import/nedbank</c> — upload a Nedbank OFX file; it is parsed,
///   renumbered, and pushed into Acumatica (PVMBankFeed).</item>
///   <item><c>POST /api/banking/investec/refresh</c> — pull Investec transactions for a date
///   window and import them into Acumatica.</item>
/// </list>
/// </summary>
public static class BankImportEndpoints
{
    private const int RecentStatementCount = 5;
    private const string AutomaticMode = "Automatic";

    public static IEndpointRouteBuilder MapBankImportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/banking");

        group.MapGet("/status", GetStatusAsync)
            .RequireAuthorization();

        group.MapPost("/import/nedbank/preview", PreviewNedbankAsync)
            .RequireAuthorization("Invoices.Write")
            .DisableAntiforgery();

        group.MapPost("/import/nedbank", ImportNedbankAsync)
            .RequireAuthorization("Invoices.Write")
            .DisableAntiforgery();

        group.MapPost("/investec/refresh", RefreshInvestecAsync)
            .RequireAuthorization("Invoices.Write");

        return app;
    }

    private static async Task<IResult> GetStatusAsync(
        BankingStatusRefresher status,
        CancellationToken cancellationToken)
        => Results.Ok(await status.GetAsync(cancellationToken));

    /// <summary>
    /// Reads every cash account from Acumatica with one sign-in. Each account reports its own
    /// failure; one failed read does not fail the others.
    /// </summary>
    internal static async Task<BankingStatusRead> ReadStatusAsync(
        IAcumaticaBankStatementClient acumaticaClient,
        NedbankOptions nedbankOptions,
        InvestecOptions investecOptions,
        CancellationToken cancellationToken)
    {
        // One row per configured Nedbank account, ordered so the list does not shuffle.
        var accounts = nedbankOptions.Accounts.Values
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .Select(cashAccount => (Bank: "Nedbank", CashAccount: (string?)cashAccount, Mode: "Upload"))
            .Append((Bank: "Investec", CashAccount: investecOptions.CashAccount, Mode: AutomaticMode))
            .ToList();

        var toRead = accounts
            .Where(account => !string.IsNullOrWhiteSpace(account.CashAccount))
            .Select(account => account.CashAccount!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var reads = (await acumaticaClient.ReadRecentStatementsAsync(toRead, RecentStatementCount, cancellationToken))
            .GroupBy(read => read.CashAccount, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var statuses = new List<BankAccountStatus>(accounts.Count);
        foreach (var (bank, cashAccount, mode) in accounts)
        {
            if (string.IsNullOrWhiteSpace(cashAccount))
            {
                statuses.Add(new BankAccountStatus(bank, string.Empty, mode, false, null, null, []));
                continue;
            }

            var read = reads.GetValueOrDefault(cashAccount);
            if (read is null || read.Failure is not null)
            {
                failures[cashAccount] = read?.Failure ?? "Acumatica returned no answer for this account";
                statuses.Add(new BankAccountStatus(bank, cashAccount, mode, false, null, null, []));
                continue;
            }

            var latest = read.Statements.Count == 0 ? null : read.Statements[0];
            statuses.Add(new BankAccountStatus(
                bank,
                cashAccount,
                mode,
                true,
                ImportedThrough(mode, latest),
                latest?.EndingBalance,
                read.Statements));
        }

        return new BankingStatusRead(new BankingStatusResponse(statuses), failures);
    }

    /// <summary>
    /// The last day whose transactions are in Acumatica. The Investec feed runs at 05:00 and
    /// dates its statement with the run day, before that day has any transactions, so its
    /// last complete day is the day before the statement end date. An uploaded statement
    /// ends on the last day it covers.
    /// </summary>
    internal static DateOnly? ImportedThrough(string mode, BankStatementSummary? latest)
    {
        if (latest is null)
        {
            return null;
        }

        return mode == AutomaticMode ? latest.EndBalanceDate.AddDays(-1) : latest.EndBalanceDate;
    }

    private static async Task<IResult> PreviewNedbankAsync(
        IFormFile file,
        NedbankStatementImportService importer,
        CancellationToken cancellationToken)
        => await ReadAndRunAsync(
            file,
            async ofx => Results.Ok(await importer.PreviewAsync(ofx, cancellationToken)),
            cancellationToken);

    internal static async Task<IResult> ImportNedbankAsync(
        IFormFile file,
        NedbankStatementImportService importer,
        BankingStatusRefresher status,
        CancellationToken cancellationToken)
        => await ReadAndRunAsync(
            file,
            async ofx =>
            {
                var result = await importer.ImportAsync(ofx, cancellationToken);
                await status.TryRefreshAsync(cancellationToken);
                return Results.Ok(new NedbankImportResponse(
                    file.FileName,
                    result.LinesImported,
                    result.StatementReference,
                    result.PeriodStart,
                    result.PeriodEnd,
                    result.OpeningBalance,
                    result.ClosingBalance,
                    result.AlreadyImportedCount));
            },
            cancellationToken);

    private static async Task<IResult> ReadAndRunAsync(
        IFormFile file,
        Func<string, Task<IResult>> run,
        CancellationToken cancellationToken)
    {
        if (file.Length == 0)
        {
            return Results.BadRequest(new { message = "No file uploaded, or the file is empty." });
        }

        string ofx;
        using (var reader = new StreamReader(file.OpenReadStream()))
        {
            ofx = await reader.ReadToEndAsync(cancellationToken);
        }

        try
        {
            return await run(ofx);
        }
        catch (UnknownBankAccountException exception)
        {
            // The file is readable but is for an account we do not import into. Say so plainly;
            // this is the common case when somebody uploads a different branch's statement.
            return Results.BadRequest(new { file = file.FileName, message = exception.Message });
        }
        catch (FormatException exception)
        {
            return Results.BadRequest(new { file = file.FileName, message = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            // Configuration or Acumatica-side failure (for example a missing cash account).
            return Results.Problem(exception.Message);
        }
    }

    private static async Task<IResult> RefreshInvestecAsync(
        DateOnly? fromDate,
        DateOnly? toDate,
        InvestecBankFeedRefreshService refreshService,
        BankingStatusRefresher status,
        CancellationToken cancellationToken)
    {
        var to = toDate ?? DateOnly.FromDateTime(DateTimeOffset.UtcNow.UtcDateTime);
        var from = fromDate ?? to.AddDays(-30);
        if (from > to)
        {
            return Results.BadRequest(new { message = "fromDate must be on or before toDate." });
        }

        try
        {
            var result = await refreshService.RefreshAsync(from, to, cancellationToken);
            await status.TryRefreshAsync(cancellationToken);
            return Results.Ok(result);
        }
        catch (InvalidOperationException exception)
        {
            return Results.Problem(exception.Message);
        }
    }
}

/// <summary>How far each cash account is imported.</summary>
public sealed record BankingStatusResponse(IReadOnlyList<BankAccountStatus> Accounts);

/// <summary>
/// One cash account on the bank import page. <paramref name="Available"/> is false when
/// Acumatica could not be read, so the page can say so instead of showing a wrong date.
/// </summary>
public sealed record BankAccountStatus(
    string Bank,
    string CashAccount,
    string Mode,
    bool Available,
    DateOnly? ImportedThrough,
    decimal? ClosingBalance,
    IReadOnlyList<BankStatementSummary> RecentStatements,
    bool Stale = false,
    DateTimeOffset? ReadAt = null);

/// <summary>Response for a Nedbank OFX import.</summary>
public sealed record NedbankImportResponse(
    string FileName,
    int LinesImported,
    string? StatementReference,
    DateOnly? PeriodStart,
    DateOnly? PeriodEnd,
    decimal OpeningBalance,
    decimal ClosingBalance,
    int AlreadyImportedCount);

/// <summary>One status read: the accounts, and the reason for each account that failed.</summary>
public sealed record BankingStatusRead(
    BankingStatusResponse Response,
    IReadOnlyDictionary<string, string> Failures);
