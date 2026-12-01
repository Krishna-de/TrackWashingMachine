namespace TrackWashingMachine.Models;

/// <summary>Kinds of <see cref="PaymentEntry"/>.</summary>
public static class EntryKinds
{
    /// <summary>Money received from the tenant. Always positive.</summary>
    public const string Payment = "payment";
    /// <summary>
    /// A balance change with no money received: positive credits the tenant (e.g. a faulty
    /// cycle), negative undoes something recorded by mistake. Always carries a reason.
    /// </summary>
    public const string Correction = "correction";
}

/// <summary>
/// One line on a tenant's account other than a cycle charge: a payment or a correction.
/// Entries are never edited — a mistake is fixed by deleting the entry or adding a
/// correction — so the account always shows exactly what happened.
/// </summary>
public class PaymentEntry
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Kind { get; set; } = EntryKinds.Payment;
    /// <summary>Positive lowers what the tenant owes; negative raises it.</summary>
    public double Amount { get; set; }
    /// <summary>When the money moved (or the correction applies), UTC.</summary>
    public DateTime PaidAt { get; set; }
    public string Notes { get; set; } = "";
    /// <summary>When the entry was typed in, UTC.</summary>
    public DateTime CreatedAt { get; set; }
    /// <summary>Only on entries migrated from the old one-total-per-month payments.</summary>
    public string? LegacyMonth { get; set; }
}

/// <summary>
/// A tenant's account position: every cycle charge ever, minus every payment and
/// correction ever. This is the only "what is owed" figure; every screen shows it.
/// </summary>
public class AccountSummary
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string Apartment { get; set; } = "";
    public bool IsArchived { get; set; }

    public int CycleCount { get; set; }
    public double TotalCharged { get; set; }
    /// <summary>Net of all payments and corrections.</summary>
    public double TotalPaid { get; set; }

    /// <summary>Positive = tenant owes. Negative = tenant is in credit.</summary>
    public double Balance => Math.Round(TotalCharged - TotalPaid, 2);
    public double Owed   => Math.Max(0,  Balance);
    public double Credit => Math.Max(0, -Balance);

    /// <summary>
    /// The part of <see cref="Owed"/> that comes from charges before the current month.
    /// Payments settle the oldest charges first, so this is what is genuinely late.
    /// </summary>
    public double Overdue { get; set; }

    public DateTime? LastPaymentAt { get; set; }
    public double? LastPaymentAmount { get; set; }
}

/// <summary>One tenant's line on the admin billing page for a single month.</summary>
public class MonthlyBill
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string Apartment { get; set; } = "";
    public bool IsArchived { get; set; }
    public string Month { get; set; } = "";

    public int CycleCount { get; set; }
    public double TotalHours { get; set; }
    public double TotalKWh { get; set; }
    /// <summary>Cycle charges started in this month.</summary>
    public double Charged { get; set; }
    /// <summary>Payments and corrections dated in this month, net.</summary>
    public double Paid { get; set; }

    /// <summary>Account balance at the start of the month. Positive = owed.</summary>
    public double OpeningBalance { get; set; }
    public double ClosingBalance => Math.Round(OpeningBalance + Charged - Paid, 2);

    /// <summary>Account balance today, and how much of it is late.</summary>
    public double Balance { get; set; }
    public double Overdue { get; set; }
}

/// <summary>
/// One line on a tenant's bank-style statement: a cycle charge, a payment or a correction,
/// oldest first, with the running balance after it.
/// </summary>
public class LedgerEntry
{
    public DateTime Date { get; set; }
    /// <summary>"charge", "payment" or "correction".</summary>
    public string Kind { get; set; } = "";
    /// <summary>Effect on the tenant: charges negative, payments positive, corrections either.</summary>
    public double Amount { get; set; }
    /// <summary>Running balance after this line. Positive = tenant owes.</summary>
    public double Balance { get; set; }

    // Charge detail
    public int?    RecordId { get; set; }
    public string? Machine  { get; set; }
    public double? Minutes  { get; set; }
    public double? Kwh      { get; set; }

    // Payment / correction detail
    public int?    EntryId     { get; set; }
    public string? Notes       { get; set; }
    public string? LegacyMonth { get; set; }
}

/// <summary>Everything the account screen needs for one tenant.</summary>
public class AccountView
{
    public AccountSummary Summary { get; set; } = new();
    public List<LedgerEntry> Entries { get; set; } = new();
}
