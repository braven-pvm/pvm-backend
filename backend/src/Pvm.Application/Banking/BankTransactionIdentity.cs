using System.Globalization;

namespace Pvm.Application.Banking;

/// <summary>
/// One comparison key per bank transaction, whatever form the bank sent its id in.
/// </summary>
/// <remarks>
/// Investec sent <c>transactionId</c> as a booking date plus a 13-digit account sequence
/// (<c>202612030000000009450</c>) until 4 December 2026, then the sequence alone
/// (<c>0000000009381</c>). The same transaction therefore arrived under two ids, and the
/// 5 December run re-imported 73 lines that were already in Acumatica. Every id is reduced
/// to the sequence before it is written or compared, so either form matches the other.
/// Ids of any other shape (NED- hashes, INV- hashes) pass through unchanged.
/// </remarks>
public static class BankTransactionIdentity
{
    private const int DatePrefixLength = 8;
    private const int SequenceLength = 13;

    public static string Key(string extTranId)
    {
        ArgumentNullException.ThrowIfNull(extTranId);
        var id = extTranId.Trim();
        if (id.Length != DatePrefixLength + SequenceLength || !id.All(char.IsAsciiDigit))
        {
            return id;
        }

        return DateOnly.TryParseExact(
                id[..DatePrefixLength], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? id[DatePrefixLength..]
            : id;
    }
}
