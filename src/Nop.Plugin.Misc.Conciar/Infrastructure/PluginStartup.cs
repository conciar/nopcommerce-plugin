using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nop.Core.Infrastructure;
using Nop.Plugin.Misc.Conciar.Services;
using Nop.Services.Catalog;
using Nop.Services.Discounts;
using Nop.Services.Orders;
using Nop.Web.Framework.Infrastructure.Extensions;

namespace Nop.Plugin.Misc.Conciar.Infrastructure;

public class PluginStartup : INopStartup
{
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpClient<ConciarApi>().WithProxy();
        services.AddScoped<StateStore>();
        services.AddScoped<ConciarAccount>();
        services.AddScoped<ConciarRentals>();
        services.AddScoped<ConciarOrders>();
        services.AddScoped<ConciarCatalogue>();
        services.AddScoped<ConciarUnits>();
        services.AddScoped<ConciarStock>();
        services.AddScoped<ConciarImporter>();
        services.AddScoped<ConciarExporter>();
        services.AddScoped<ConciarSums>();
        services.AddScoped<ConciarVouchers>();
        services.AddScoped<ConciarSales>();
        services.AddScoped<ConciarGoods>();

        Interceptor<IPriceCalculationService>.Add<PriceInterceptor>(services);
        Interceptor<IShoppingCartService>.Add<CartInterceptor>(services);
        Interceptor<IOrderProcessingService>.Add<OrderInterceptor>(services);
        Interceptor<IDiscountService>.Add<DiscountInterceptor>(services);
        Interceptor<IGiftCardService>.Add<GiftCardInterceptor>(services);
    }

    public void Configure(IApplicationBuilder application)
    {
    }

    /// <summary>After nopCommerce (2000) and plugins that replace its services.</summary>
    public int Order => 100_000;
}
