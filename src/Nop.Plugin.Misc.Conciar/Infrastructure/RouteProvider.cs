using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Nop.Web.Framework;
using Nop.Web.Framework.Mvc.Routing;

namespace Nop.Plugin.Misc.Conciar.Infrastructure;

public class RouteProvider : IRouteProvider
{
    public const string CONFIGURE = "Plugin.Misc.Conciar.Configure";

    public void RegisterRoutes(IEndpointRouteBuilder routes)
    {
        // Conciar only sends people back to exactly this address: Admin/Conciar/Callback.
        routes.MapControllerRoute(CONFIGURE, "Admin/Conciar/{action=Configure}", new { controller = "Conciar", area = AreaNames.ADMIN });
        routes.MapControllerRoute("Plugin.Misc.Conciar.Month", "conciar/month/{productId:int}/{month}", new { controller = "ConciarRental", action = "Month" });
        routes.MapControllerRoute("Plugin.Misc.Conciar.Period", "conciar/period/{productId:int}/{start}/{end}", new { controller = "ConciarRental", action = "Period" });
    }

    public int Priority => 10;
}
