using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nop.Core.Domain.Catalog;
using Nop.Core.Domain.Customers;
using Nop.Core.Domain.Orders;
using Nop.Plugin.Misc.Conciar.Services;
using Nop.Core;
using Nop.Core.Domain.Discounts;
using Nop.Services.Catalog;
using Nop.Services.Discounts;
using Nop.Services.Orders;
using Nop.Services.Payments;

namespace Nop.Plugin.Misc.Conciar.Infrastructure;

/// <summary>
/// Stands in front of a service of nopCommerce and changes only a few of its methods. The service itself
/// stays whatever was registered, so this works next to other plugins that replace it.
/// </summary>
public class Interceptor<TService> : DispatchProxy where TService : class
{
    protected TService Inner { get; private set; }

    protected IServiceProvider Services { get; private set; }

    /// <summary>Puts <typeparamref name="TInterceptor"/> in front of what is registered now.</summary>
    public static void Add<TInterceptor>(IServiceCollection services) where TInterceptor : Interceptor<TService>
    {
        var registered = services.Last(d => d.ServiceType == typeof(TService) && !d.IsKeyedService);
        services.Replace(ServiceDescriptor.Describe(typeof(TService), provider =>
        {
            var proxy = (Interceptor<TService>)(object)Create<TService, TInterceptor>();
            proxy.Services = provider;
            proxy.Inner = (TService)(registered.ImplementationInstance
                ?? registered.ImplementationFactory?.Invoke(provider)
                ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!));

            return proxy;
        }, registered.Lifetime));
    }

    protected override object Invoke(MethodInfo method, object[] args) =>
        method.Invoke(Inner, BindingFlags.DoNotWrapExceptions, null, args, null);

    protected T Get<T>() => Services.GetRequiredService<T>();
}

/// <summary>A linked product costs what Conciar asks for the period.</summary>
public class PriceInterceptor : Interceptor<IPriceCalculationService>
{
    protected override object Invoke(MethodInfo method, object[] args)
    {
        // Three methods have this name; all have the product first and end with the dates of the rental.
        if (method.Name == nameof(IPriceCalculationService.GetFinalPriceAsync) && args.Length >= 8 && args[0] is Product { IsRental: true } product
            && args[^2] is DateTime start && args[^1] is DateTime end)
        {
            var overridden = args.Length == 9;

            return PriceAsync(product, (Customer)args[1], (Nop.Core.Domain.Stores.Store)args[2], overridden ? (decimal?)args[3] : null,
                (decimal)args[^5], (bool)args[^4], (int)args[^3], start, end);
        }

        return base.Invoke(method, args);
    }

    private async Task<(decimal, decimal, decimal, List<Nop.Core.Domain.Discounts.Discount>)> PriceAsync(Product product, Customer customer, Nop.Core.Domain.Stores.Store store,
        decimal? price, decimal additionalCharge, bool includeDiscounts, int quantity, DateTime start, DateTime end)
    {
        var asked = await Get<ConciarRentals>().PeriodPriceAsync(product, customer, start, end);

        return await Inner.GetFinalPriceAsync(product, customer, store, asked ?? price, additionalCharge, includeDiscounts, quantity, start, end);
    }
}

/// <summary>Nothing goes into the cart, or stays there without a warning, that isn't free.</summary>
public class CartInterceptor : Interceptor<IShoppingCartService>
{
    protected override object Invoke(MethodInfo method, object[] args)
    {
        switch (method.Name)
        {
            case nameof(IShoppingCartService.AddToCartAsync) when args[2] is ShoppingCartType.ShoppingCart:
                return AddAsync(method, args);
            case nameof(IShoppingCartService.UpdateShoppingCartItemAsync):
                return UpdateAsync(method, args);
            case nameof(IShoppingCartService.GetShoppingCartItemWarningsAsync) when args[1] is ShoppingCartType.ShoppingCart:
                return WarningsAsync(method, args);
            default:
                return base.Invoke(method, args);
        }
    }

    private Task<IList<string>> InnerAsync(MethodInfo method, object[] args) => (Task<IList<string>>)base.Invoke(method, args);

    // (customer, product, type, storeId, attributesXml, enteredPrice, start, end, quantity, ...)
    private async Task<IList<string>> AddAsync(MethodInfo method, object[] args)
    {
        var product = (Product)args[1];
        var warning = await WarningAsync((Customer)args[0], product, (int)args[3], (DateTime?)args[6], (DateTime?)args[7], (int)args[8], 0);

        return warning is null ? await InnerAsync(method, args) : [warning];
    }

    // (customer, cartItemId, attributesXml, enteredPrice, start, end, quantity, ...)
    private async Task<IList<string>> UpdateAsync(MethodInfo method, object[] args)
    {
        var customer = (Customer)args[0];
        var quantity = (int)args[6];
        if (customer is not null && quantity > 0)
        {
            var item = (await Inner.GetShoppingCartAsync(customer, ShoppingCartType.ShoppingCart)).FirstOrDefault(i => i.Id == (int)args[1]);
            if (item is not null && await Get<IProductService>().GetProductByIdAsync(item.ProductId) is { } product)
            {
                var warning = await WarningAsync(customer, product, item.StoreId, (DateTime?)args[4], (DateTime?)args[5], quantity, item.Id);
                if (warning is not null)
                    return [warning];
            }
        }

        return await InnerAsync(method, args);
    }

    // (customer, type, product, storeId, attributesXml, enteredPrice, start, end, quantity, addRequired, cartItemId, ...)
    private async Task<IList<string>> WarningsAsync(MethodInfo method, object[] args)
    {
        var warnings = await InnerAsync(method, args);
        var warning = await WarningAsync((Customer)args[0], (Product)args[2], (int)args[3], (DateTime?)args[6], (DateTime?)args[7], (int)args[8], (int)args[10]);
        if (warning is not null && !warnings.Contains(warning))
            warnings.Add(warning);

        return warnings;
    }

    private async Task<string> WarningAsync(Customer customer, Product product, int storeId, DateTime? start, DateTime? end, int quantity, int cartItemId)
    {
        var rentals = Get<ConciarRentals>();
        if (product is null || await rentals.LinkAsync(product.Id) is null)
            return null;

        var cart = customer is null ? [] : await Inner.GetShoppingCartAsync(customer, ShoppingCartType.ShoppingCart, storeId, product.Id);

        return await rentals.WarningAsync(product, start, end, quantity, cart, cartItemId);
    }
}

/// <summary>No order without its rentals, coupons and gift cards held in Conciar first.</summary>
public class OrderInterceptor : Interceptor<IOrderProcessingService>
{
    protected override object Invoke(MethodInfo method, object[] args)
    {
        return method.Name == nameof(IOrderProcessingService.PlaceOrderAsync) && args[0] is ProcessPaymentRequest request
            ? Get<ConciarSales>().PlaceAsync(request, () => Get<ConciarOrders>().PlaceAsync(request, () => Inner.PlaceOrderAsync(request)))
            : base.Invoke(method, args);
    }
}

/// <summary>Conciar's coupons next to the shop's own discounts.</summary>
public class DiscountInterceptor : Interceptor<IDiscountService>
{
    protected override object Invoke(MethodInfo method, object[] args)
    {
        switch (method.Name)
        {
            // (type, couponCode, name, showHidden, start, end, isActive, vendorId)
            case nameof(IDiscountService.GetAllDiscountsAsync) when args[2] is null && args[4] is null && args[5] is null:
                return FindAsync(method, args);
            // (discount, customer, codes); another one has (discount, customer) and calls it
            case nameof(IDiscountService.ValidateDiscountAsync) when args is [Discount discount, Customer customer, string[] codes]:
                return ValidateAsync(method, args, discount, customer, codes);
            case nameof(IDiscountService.GetPreferredDiscount):
                var (applied, amount) = Get<ConciarVouchers>().Prefer((IList<Discount>)args[0], (decimal)args[1], own =>
                {
                    var best = Inner.GetPreferredDiscount(own, (decimal)args[1], out var off);

                    return (best, off);
                });
                args[2] = amount;

                return applied;
            default:
                return base.Invoke(method, args);
        }
    }

    private async Task<IList<Discount>> FindAsync(MethodInfo method, object[] args) =>
        await Get<ConciarVouchers>().FoundAsync(await (Task<IList<Discount>>)base.Invoke(method, args), (DiscountType?)args[0], (string)args[1]);

    private async Task<DiscountValidationResult> ValidateAsync(MethodInfo method, object[] args, Discount discount, Customer customer, string[] codes) =>
        await Get<ConciarVouchers>().ValidateAsync(await (Task<DiscountValidationResult>)base.Invoke(method, args), discount, customer, codes);
}

/// <summary>Conciar's gift cards next to the shop's own.</summary>
public class GiftCardInterceptor : Interceptor<IGiftCardService>
{
    protected override object Invoke(MethodInfo method, object[] args) => method.Name switch
    {
        // (purchasedWithOrderId, usedWithOrderId, from, to, isActivated, couponCode, ...)
        nameof(IGiftCardService.GetAllGiftCardsAsync) when args[0] is null && args[1] is null && args[5] is string { Length: > 0 } code => FindAsync(method, args, code),
        nameof(IGiftCardService.GetActiveGiftCardsAppliedByCustomerAsync) => ActiveAsync(method, args),
        _ => base.Invoke(method, args)
    };

    private async Task<IPagedList<GiftCard>> FindAsync(MethodInfo method, object[] args, string code) =>
        await Get<ConciarVouchers>().FoundAsync(await (Task<IPagedList<GiftCard>>)base.Invoke(method, args), code);

    private async Task<IList<GiftCard>> ActiveAsync(MethodInfo method, object[] args) =>
        await Get<ConciarVouchers>().ActiveAsync(await (Task<IList<GiftCard>>)base.Invoke(method, args), (Customer)args[0]);
}
