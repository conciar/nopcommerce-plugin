using Nop.Services.Logging;
using Nop.Services.ScheduleTasks;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>Every five minutes: orders Conciar doesn't know yet, what changed there, stock, and once an hour all products.</summary>
public class SyncTask(ConciarAccount account, ConciarApi api, ConciarOrders orders, ConciarCatalogue catalogue, ConciarGoods goods, ILogger logger) : IScheduleTask
{
    public const string TYPE = "Nop.Plugin.Misc.Conciar.Services.SyncTask, Nop.Plugin.Misc.Conciar";

    public async Task ExecuteAsync()
    {
        if (await account.GetAsync() is null)
            return;

        // One that fails must not keep the others from running.
        foreach (var step in new[] { api.KeepAliveAsync, () => orders.SendPendingAsync(), orders.PullChangesAsync, catalogue.SyncWhenDueAsync, () => goods.SyncAsync(120) })
        {
            try
            {
                await step();
            }
            catch (ConciarException e)
            {
                await logger.WarningAsync($"Conciar: {e.Message} ({e.Code})");
            }
        }
    }
}
