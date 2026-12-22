using Xunit;

namespace CsApp.Tests;

public class ReceiptTests
{
    [Fact]
    public void Shows_the_total() => Assert.Equal("Total: 90", Receipt.Text(50, 2));
}
