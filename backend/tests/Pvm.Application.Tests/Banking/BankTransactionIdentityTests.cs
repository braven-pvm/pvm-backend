using Pvm.Application.Banking;
using Xunit;

namespace Pvm.Application.Tests.Banking;

public class BankTransactionIdentityTests
{
    [Theory]
    [InlineData("202612030000000009450", "0000000009450")]
    [InlineData("0000000009450", "0000000009450")]
    [InlineData(" 202612030000000009450 ", "0000000009450")]
    public void Key_reduces_both_investec_id_forms_to_the_sequence(string id, string expected)
        => Assert.Equal(expected, BankTransactionIdentity.Key(id));

    [Theory]
    [InlineData("NED-0A1B2C3D4E5F60718293A4B5C6D7")]
    [InlineData("INV-ABC")]
    [InlineData("FT26010008488997")]
    [InlineData("999913990000000009450")] // 21 digits, but the prefix is not a date
    public void Key_leaves_other_ids_unchanged(string id)
        => Assert.Equal(id, BankTransactionIdentity.Key(id));
}
