using Boo.Extensibility;

namespace Boo.Services;

/// <summary>
/// The account, if an extension sets one (<see cref="IBooHost.SetAccount"/>). There are no servers or licences here: that's the
/// extension's business. Without any, BooSight shows nothing about accounts and works fully.
/// </summary>
public static class Accounts
{
    public static IAccount? Current { get; private set; }

    public static bool Available => Current is not null;

    /// <summary>Does the plan include this feature? Without an account, no.</summary>
    public static bool Has(string feature) => Current?.Has(feature) == true;

    /// <summary>The session or plan changed (may arrive from another thread).</summary>
    public static event Action? Changed;

    internal static void Set(IAccount account)
    {
        if (Current is not null) Current.Changed -= Relay;
        Current = account;
        account.Changed += Relay;
        Relay();
    }

    private static void Relay() => Changed?.Invoke();

    /// <summary>What an extension sees when none has set an account: signed out and free plan.</summary>
    internal sealed class None : IAccount
    {
        public static readonly None Instance = new();
        public bool SignedIn => false;
        public string? Email => null;
        public Plan Plan => Plan.Free;
        public DateTime? ValidUntil => null;
        public bool Has(string feature) => false;
        public Task<string?> SignInAsync(Action<string> showCode, CancellationToken ct) => Task.FromResult<string?>(null);
        public void SignOut() { }
        public void OpenPlans() { }
        public event Action? Changed { add { } remove { } }
    }
}
