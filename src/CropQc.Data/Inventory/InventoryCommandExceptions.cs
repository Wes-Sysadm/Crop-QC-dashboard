using System.Text.Json;
using CropQc.Data.Exceptions;
using CropQc.Shared.Inventory;
using Microsoft.Extensions.Logging;

namespace CropQc.Data.Inventory;

public sealed partial class InventoryCommandExecutor
{
    // Called only after a known rejection and disposal of the business transaction.
    // A cancellation or recorder outage must never replace the business result.
    private async Task RecordOriginFailuresAsync(InventoryCommand command,
        Dictionary<InventoryPositionEvidence, OriginFailure> failures)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            foreach (var group in failures.Where(x => x.Value.LedgerId != null)
                .GroupBy(x => (x.Value.Code, x.Value.WarehouseId, x.Value.LedgerId)))
            {
                var issue = group.First().Value;
                var records = group.SelectMany(x => x.Value.Records).Distinct().ToArray();
                var evidence = JsonSerializer.SerializeToElement(new
                {
                    Operation = command.Kind.ToString(),
                    issue.LedgerId,
                    issue.ReceiptId,
                    issue.Arrival,
                    issue.Recorded,
                    Positions = group.Select(x => new { x.Key.Location.RoomId, x.Key.Location.WarehouseId, x.Key.AuthoritativeQuantity })
                });
                await exceptions!.RecordAsync(new("Inventory", issue.Code, "Blocking", issue.WarehouseId,
                    $"Ledger:{issue.LedgerId}", $"{command.ActorId}:{command.Kind}:{command.OperationKey}",
                    issue.Detail, "The selected stock cannot be used until its history is verified.",
                    "Review the recorded arrival, quantity audit and funded custody movements with an administrator.",
                    records, evidence, command.ActorId), timeout.Token);
            }
        }
        catch (Exception ex)
        {
            logger?.LogError("Origin exception recording failed ({ErrorType}). The inventory command remains rejected.", ex.GetType().Name);
        }
    }
}
