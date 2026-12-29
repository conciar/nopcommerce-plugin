using FluentMigrator;
using FluentMigrator.Builders.Create.Table;
using Nop.Data.Extensions;
using Nop.Data.Mapping.Builders;
using Nop.Data.Migrations;
using Nop.Plugin.Misc.Conciar.Domain;

namespace Nop.Plugin.Misc.Conciar.Data;

[NopMigration("2026-12-29 10:00:00", "Misc.Conciar schema", MigrationProcessType.Installation)]
public class SchemaMigration : Migration
{
    public override void Up()
    {
        this.CreateTableIfNotExists<ConciarState>();
        this.CreateTableIfNotExists<ConciarLink>();
        this.CreateTableIfNotExists<ConciarOrder>();
        this.CreateTableIfNotExists<ConciarProduct>();
        this.CreateTableIfNotExists<ConciarCorrection>();
        this.CreateTableIfNotExists<ConciarSale>();
        this.CreateTableIfNotExists<ConciarVoucher>();
        this.CreateTableIfNotExists<ConciarHold>();
    }

    public override void Down()
    {
        this.DeleteTableIfExists<ConciarHold>();
        this.DeleteTableIfExists<ConciarVoucher>();
        this.DeleteTableIfExists<ConciarSale>();
        this.DeleteTableIfExists<ConciarCorrection>();
        this.DeleteTableIfExists<ConciarProduct>();
        this.DeleteTableIfExists<ConciarOrder>();
        this.DeleteTableIfExists<ConciarLink>();
        this.DeleteTableIfExists<ConciarState>();
    }
}

public class ConciarStateBuilder : NopEntityBuilder<ConciarState>
{
    public override void MapEntity(CreateTableExpressionBuilder table) => table
        .WithColumn(nameof(ConciarState.Name)).AsString(100).NotNullable().Unique()
        .WithColumn(nameof(ConciarState.Value)).AsString(int.MaxValue).Nullable();
}

public class ConciarLinkBuilder : NopEntityBuilder<ConciarLink>
{
    public override void MapEntity(CreateTableExpressionBuilder table) => table
        .WithColumn(nameof(ConciarLink.ProductId)).AsInt32().NotNullable().Unique()
        .WithColumn(nameof(ConciarLink.ItemId)).AsInt32().NotNullable().Unique()
        .WithColumn(nameof(ConciarLink.Name)).AsString(400).Nullable()
        .WithColumn(nameof(ConciarLink.Deposit)).AsDecimal(18, 4).Nullable();
}

public class ConciarOrderBuilder : NopEntityBuilder<ConciarOrder>
{
    public override void MapEntity(CreateTableExpressionBuilder table) => table
        .WithColumn(nameof(ConciarOrder.OrderGuid)).AsGuid().NotNullable().Unique()
        .WithColumn(nameof(ConciarOrder.OrderId)).AsInt32().NotNullable().Indexed()
        .WithColumn(nameof(ConciarOrder.Error)).AsString(1000).Nullable()
        .WithColumn(nameof(ConciarOrder.Sent)).AsString(64).Nullable()
        .WithColumn(nameof(ConciarOrder.Bookings)).AsString(int.MaxValue).Nullable();
}

public class ConciarProductBuilder : NopEntityBuilder<ConciarProduct>
{
    public override void MapEntity(CreateTableExpressionBuilder table) => table
        .WithColumn(nameof(ConciarProduct.ProductId)).AsInt32().NotNullable().Indexed()
        .WithColumn(nameof(ConciarProduct.ConciarId)).AsInt32().NotNullable().Indexed()
        .WithColumn(nameof(ConciarProduct.Name)).AsString(400).Nullable()
        .WithColumn(nameof(ConciarProduct.Hash)).AsString(64).Nullable()
        .WithColumn(nameof(ConciarProduct.Run)).AsString(32).Nullable()
        .WithColumn(nameof(ConciarProduct.Data)).AsString(int.MaxValue).Nullable();
}

public class ConciarCorrectionBuilder : NopEntityBuilder<ConciarCorrection>
{
    public override void MapEntity(CreateTableExpressionBuilder table) => table
        .WithColumn(nameof(ConciarCorrection.CorrectionGuid)).AsGuid().NotNullable().Unique();
}

public class ConciarSaleBuilder : NopEntityBuilder<ConciarSale>
{
    public override void MapEntity(CreateTableExpressionBuilder table) => table
        .WithColumn(nameof(ConciarSale.OrderId)).AsInt32().NotNullable().Unique()
        .WithColumn(nameof(ConciarSale.Error)).AsString(1000).Nullable()
        .WithColumn(nameof(ConciarSale.Sent)).AsString(64).Nullable()
        .WithColumn(nameof(ConciarSale.Reference)).AsString(100).Nullable()
        .WithColumn(nameof(ConciarSale.Vouchers)).AsString(int.MaxValue).Nullable()
        .WithColumn(nameof(ConciarSale.Shipments)).AsString(int.MaxValue).Nullable();
}

public class ConciarVoucherBuilder : NopEntityBuilder<ConciarVoucher>
{
    public override void MapEntity(CreateTableExpressionBuilder table) => table
        .WithColumn(nameof(ConciarVoucher.Kind)).AsString(16).NotNullable()
        .WithColumn(nameof(ConciarVoucher.EntityId)).AsInt32().NotNullable().Indexed()
        .WithColumn(nameof(ConciarVoucher.Label)).AsString(100).Nullable();
}

public class ConciarHoldBuilder : NopEntityBuilder<ConciarHold>
{
    public override void MapEntity(CreateTableExpressionBuilder table) => table
        .WithColumn(nameof(ConciarHold.HoldGuid)).AsGuid().NotNullable().Unique()
        .WithColumn(nameof(ConciarHold.OrderGuid)).AsGuid().NotNullable().Indexed()
        .WithColumn(nameof(ConciarHold.Vouchers)).AsString(int.MaxValue).Nullable();
}
