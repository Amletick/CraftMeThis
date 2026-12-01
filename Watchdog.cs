using System;

namespace CraftMeThis;

/// <summary>
/// One no-progress watchdog for every phase of a run. Each tick the plugin hands it a "progress signature": the phase,
/// its status line, the bag counts of everything the cart is about, the currencies and where the character stands.
/// Anything that moves forward — an item bought or crafted, a gemstone, a few steps walked, a new status from Vulcan,
/// AutoDuty, Hunter or AFG — changes it. When it has not changed for the phase's limit, the watchdog asks for a retry
/// once, and if the retry does not move anything either, to skip the phase and go on with the next one.
/// </summary>
public sealed class Watchdog
{
    public enum Action { None, Retry, Skip }

    private Phase phase = Phase.Idle;
    private string sig = "";
    private DateTime since;
    private int retries;

    /// <summary>Minutes without progress before acting: phases that legitimately wait get more time.</summary>
    public static TimeSpan Limit(Phase p, int baseMinutes) => TimeSpan.FromMinutes(p switch
    {
        Phase.Farming => Math.Max(baseMinutes, 25),        // AFG may wait a long time for a FATE to spawn
        Phase.GcFarming => Math.Max(baseMinutes, 20),      // a dungeon run keeps moving, the queue/teleport may not
        Phase.MobFarming => Math.Max(baseMinutes, 15),     // respawn timers
        _ => baseMinutes,
    });

    public void Reset()
    {
        phase = Phase.Idle;
        sig = "";
        retries = 0;
    }

    /// <returns>What to do now; also how many retries were already made for this phase.</returns>
    public (Action Act, TimeSpan Stalled) Observe(DateTime now, Phase p, string signature, int baseMinutes)
    {
        if (p != phase)
        {
            phase = p;
            sig = signature;
            since = now;
            retries = 0;
            return (Action.None, TimeSpan.Zero);
        }
        if (signature != sig)
        {
            sig = signature;
            since = now;
            return (Action.None, TimeSpan.Zero);
        }
        var stalled = now - since;
        if (stalled < Limit(p, Math.Max(2, baseMinutes))) return (Action.None, stalled);
        since = now;
        return (retries++ == 0 ? Action.Retry : Action.Skip, stalled);
    }
}
