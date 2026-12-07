namespace NexusMods.MnemonicDB.Abstractions;

/// <summary>
/// A database's schema version and the migrations it still needs.
/// </summary>
/// <param name="Current">The number of the last migration the database has been through (0 for none).</param>
/// <param name="Pending">The known migrations newer than <paramref name="Current"/>, in order.</param>
/// <param name="Newer">The database was made by an app that knows later migrations than this one.</param>
public sealed record SchemaMigrationPlan(ushort Current, ushort[] Pending, bool Newer);
