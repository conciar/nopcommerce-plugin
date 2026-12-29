using System.Text.Json;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Services.Security;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>Named values in the database. Secrets are encrypted with the shop's own key.</summary>
public class StateStore(IRepository<ConciarState> states, IEncryptionService encryption)
{
    public async Task<T> GetAsync<T>(string name, bool secret = false)
    {
        var value = (await states.Table.FirstOrDefaultAsync(s => s.Name == name))?.Value;
        if (string.IsNullOrEmpty(value))
            return default;

        try
        {
            return JsonSerializer.Deserialize<T>(secret ? encryption.DecryptText(value) : value);
        }
        catch (Exception e) when (secret && e is System.Security.Cryptography.CryptographicException or JsonException or FormatException)
        {
            // The shop's encryption key changed: connecting again is the way out.
            return default;
        }
    }

    public async Task SetAsync<T>(string name, T value, bool secret = false)
    {
        var text = JsonSerializer.Serialize(value);
        if (secret)
            text = encryption.EncryptText(text);

        var state = await states.Table.FirstOrDefaultAsync(s => s.Name == name);
        if (state is null)
            await states.InsertAsync(new ConciarState { Name = name, Value = text }, false);
        else
        {
            state.Value = text;
            await states.UpdateAsync(state, false);
        }
    }

    public async Task ForgetAsync(params string[] names)
    {
        foreach (var name in names)
            await states.DeleteAsync(s => s.Name == name);
    }
}
