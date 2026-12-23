namespace Cart;

public sealed class Basket
{
    private decimal subtotal;
    public void Add(decimal price, int quantity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(price);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        subtotal += price * quantity;
    }
    public decimal Total(decimal shipping) => subtotal == 0 ? 0 : subtotal + shipping;
}
