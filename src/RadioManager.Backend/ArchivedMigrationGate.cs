namespace RadioManager.Backend;

// Compatibility records for archives produced before Azure became the only backend.
// These retain the historical JSON shape and fail-closed activation gate, not a migration API.
public sealed record CloudMigrationGap(string Table, long Rows, string Condition);
public sealed record CloudMigrationGate(bool Ready, IReadOnlyList<CloudMigrationGap> Gaps);

// Read-only compatibility with provenance already committed to Azure Tables.
public sealed record CloudLegacyCell(string Name, string SqlType, string? Value);
public sealed record CloudLegacyRow(string Table, long Ordinal, IReadOnlyList<CloudLegacyCell> Cells)
{
    public string ArchiveKey => FormattableString.Invariant($"legacy-sql:{Table}:{Ordinal:D12}");
    public Guid Id(string column) => Guid.ParseExact(Cells.Single(c => c.Name == column).Value
        ?? throw new InvalidDataException("Archived identity is absent."), "D");
}
