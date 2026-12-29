using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.AspNetCore.Mvc.Rendering;
using Nop.Plugin.Misc.Conciar.Services;
using Nop.Web.Framework.Models;
using Nop.Web.Framework.Mvc.ModelBinding;

namespace Nop.Plugin.Misc.Conciar.Controllers;

public record ConfigureModel : BaseNopModel
{
    private const string TIME = @"^([01]\d|2[0-3]):[0-5]\d$";

    [NopResourceDisplayName("Plugins.Misc.Conciar.Fields.PickupTime"), Required, RegularExpression(TIME, ErrorMessage = "Write the time as 09:00.")]
    public string PickupTime { get; set; }

    [NopResourceDisplayName("Plugins.Misc.Conciar.Fields.ReturnTime"), Required, RegularExpression(TIME, ErrorMessage = "Write the time as 17:00.")]
    public string ReturnTime { get; set; }

    [NopResourceDisplayName("Plugins.Misc.Conciar.Fields.TaxCategoryId")]
    public int TaxCategoryId { get; set; }

    [NopResourceDisplayName("Plugins.Misc.Conciar.Fields.Publish")]
    public bool Publish { get; set; }

    [NopResourceDisplayName("Plugins.Misc.Conciar.Fields.Owner"), RegularExpression("^(conciar|shop)$")]
    public string Owner { get; set; }

    [NopResourceDisplayName("Plugins.Misc.Conciar.Fields.CategoryId")]
    public int CategoryId { get; set; }

    [NopResourceDisplayName("Plugins.Misc.Conciar.Fields.SendOrders")]
    public bool SendOrders { get; set; }

    [NopResourceDisplayName("Plugins.Misc.Conciar.Fields.Vouchers")]
    public bool Vouchers { get; set; }

    [NopResourceDisplayName("Plugins.Misc.Conciar.Fields.SalesChannelId")]
    public int? SalesChannelId { get; set; }

    [NopResourceDisplayName("Plugins.Misc.Conciar.Fields.ShippingMethodId")]
    public int? ShippingMethodId { get; set; }

    [ValidateNever]
    public List<SelectListItem> Owners { get; set; } = [];

    [ValidateNever]
    public List<SelectListItem> Categories { get; set; } = [];

    [ValidateNever]
    public List<SelectListItem> SalesChannels { get; set; } = [];

    [ValidateNever]
    public List<SelectListItem> ShippingMethods { get; set; } = [];

    [ValidateNever]
    public ConciarGoods.Status Goods { get; set; }

    /// <summary>How many products are linked, and how many orders are in Conciar.</summary>
    [ValidateNever]
    public (int Products, int Orders) Linked { get; set; }

    /// <summary>nopCommerce is set to ignore all discounts, so coupons do nothing.</summary>
    [ValidateNever]
    public bool IgnoresDiscounts { get; set; }

    [ValidateNever]
    public List<SelectListItem> TaxCategories { get; set; } = [];

    [ValidateNever]
    public ConciarAccount.Info Account { get; set; }

    /// <summary>"reconnect", "subscription" or null.</summary>
    [ValidateNever]
    public string Problem { get; set; }

    [ValidateNever]
    public string ShopCurrency { get; set; }

    [ValidateNever]
    public ConciarCatalogue.Report Catalogue { get; set; }

    [ValidateNever]
    public List<Row> Products { get; set; } = [];

    [ValidateNever]
    public List<WaitingOrder> Waiting { get; set; } = [];

    public record Row(int LinkId, int ProductId, string Name, bool Offered, bool Deleted, bool Published);

    public record WaitingOrder(int OrderId, string Error);
}
