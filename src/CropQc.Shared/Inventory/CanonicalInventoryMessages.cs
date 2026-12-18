namespace CropQc.Shared.Inventory;

public static class CanonicalInventoryMessages
{
    public static string PlacementBlocker(string operation, string destination, InventoryAvailabilityResult result) =>
        $"{operation}: destination {destination} is blocked by an inventory discrepancy "
        + $"({string.Join(", ", result.Blockers.Select(x => x.Code).Distinct())}). "
        + "No changes were saved. An administrator must review the destination's inventory and treatment evidence before retrying.";

    public static string? Blocker(InventoryAvailabilityResult result)
    {
        if (result.IsOperable) return null;
        if (result.Blockers.Any(x => x.Code == InventoryBlockerCode.StaleRead)) return "Inventory changed; reload and try again.";
        if (result.Blockers.FirstOrDefault(x => x.Code == InventoryBlockerCode.UnverifiedOrigin) is { } origin)
            return $"{result.AuthoritativeQuantity} bins on hold. Ask an administrator to check the original receipts, quantity changes and transfer records before packing ({origin.Detail}).";
        if (result.Blockers.Any(x => x.Code == InventoryBlockerCode.MissingReceiptProvenance)) return "Receipt-specific allocation is ambiguous.";
        if (result.Blockers.Any(x => x.Code == InventoryBlockerCode.InvalidCustody)) return "Inventory custody is inconsistent.";
        if (result.AuthoritativeQuantity < 0) return "This inventory has a negative balance and requires administrator review.";
        var held = $"{result.AuthoritativeQuantity} bins on hold.";
        if (result.Blockers.Any(x => x.Code == InventoryBlockerCode.ConflictingIdentity))
            return $"{held} Ask an administrator to reconcile the lot, crop, variety and production identity.";
        if (result.ReplayDiagnostics.Any(x => x.Contains("identity") || x.Contains("origin") || x.Contains("withdrawal")))
            return $"{held} Historical transactions conflict. Ask an administrator to check original receipts, corrections and transfer pairs.";
        if (result.Blockers.Any(x => x.Code == InventoryBlockerCode.MixedTreatmentAmbiguity))
            return $"{held} Treatment groups do not reconcile. Review the movement and application quantities before packing.";
        return $"{held} Missing treatment evidence. Ask an administrator to check arrival and application records.";
    }
    public static string? Result(InventoryCommandResult result) => result.Status switch
    {
        InventoryCommandStatus.Committed or InventoryCommandStatus.Replayed => null,
        InventoryCommandStatus.Stale or InventoryCommandStatus.RetryRequired => "Inventory changed; reload and try again.",
        InventoryCommandStatus.Conflict => "This operation conflicts with an earlier submission. Reload and review its status.",
        _ when result.OriginIssueCode == "DuplicateOrigin" => "No changes were saved. Ask an administrator to review duplicate inventory origins for this receipt (DuplicateOrigin).",
        _ when result.OriginIssueCode == "UnfundedWithdrawal" => "No changes were saved. A withdrawal exceeds the stock recorded at that time. Ask an administrator to check the earlier transfers (UnfundedWithdrawal).",
        _ when result.OriginIssueCode is { } code => $"No changes were saved. Ask an administrator to check the original receipts, quantity changes and transfers ({code}).",
        _ => result.Detail
    };
}
