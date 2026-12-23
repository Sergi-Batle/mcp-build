using Xunit;

namespace Cart.Tests;

public class BasketTests
{
    [Fact]
    public void EmptyBasketHasNoShippingCharge() => Assert.Equal(0m, new Basket().Total(5m));

    [Fact]
    public void ShippingIsChargedOnce()
    {
        var basket = new Basket();
        basket.Add(2.5m, 4);
        basket.Add(1m, 2);
        Assert.Equal(17m, basket.Total(5m));
    }
}
