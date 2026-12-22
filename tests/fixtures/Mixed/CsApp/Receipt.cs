namespace CsApp;

public static class Receipt
{
    public static string Text(int price, int count) => "Total: " + FsLib.Discount.total(price, count);
}
