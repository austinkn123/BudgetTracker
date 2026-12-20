using System.Text.Json.Serialization;

namespace BudgetTracker.Domain.Models;

/// <summary>
/// Represents a Plaid "Item" — the link between a BudgetTracker user and a single financial institution.
/// A user may have many active items (one per linked bank); soft-delete (<see cref="IsActive"/>) keeps history for audit.
/// </summary>
public class PlaidItem
{
    public int Id { get; set; }
    public int UserId { get; set; }

    /// <summary>Plaid's opaque item identifier (unique across all Plaid items globally).</summary>
    public string PlaidItemId { get; set; } = string.Empty;

    public string InstitutionId { get; set; } = string.Empty;
    public string InstitutionName { get; set; } = string.Empty;

    /// <summary>The Plaid access_token encrypted via ASP.NET Core Data Protection. Never logged. Never returned to the client.</summary>
    public string AccessTokenEncrypted { get; set; } = string.Empty;

    /// <summary>Cursor returned by <c>/transactions/sync</c>; sent back on the next sync to fetch only deltas.</summary>
    public string? SyncCursor { get; set; }

    public bool IsActive { get; set; } = true;
    public DateTime? ConsentExpiresAt { get; set; }
    public DateTime? LastSyncedAt { get; set; }

    /// <summary>
    /// True while the bank needs, or will soon need, the user to sign in again (update-mode Link). Set by
    /// <c>ITEM_LOGIN_REQUIRED</c> and the <c>PENDING_*</c> webhooks; cleared only by <c>LOGIN_REPAIRED</c> or the client's
    /// reconnected call, never by a successful sync.
    /// </summary>
    public bool NeedsReconnect { get; set; }
    public DateTime CreatedAt { get; set; }

    // Navigations stay out of JSON: EF fills them from whatever the DbContext tracks (see JsonNavigationTests).
    [JsonIgnore]
    public User User { get; set; } = null!;
    [JsonIgnore]
    public ICollection<PlaidAccount> Accounts { get; set; } = [];
}
