// CapacitorPower - adds stored capacitor power to a ship's Power pool and charges capacitors from the surplus.
//
// Vanilla power (verified in decompile, Nebulous.dll 0.6.2):
//   ShipController.CoroutineInternalTick runs Ship.RunResourceTick every 0.25 s on the server AND on every client.
//   For each Ticked pool: Reset() -> TickProducers() (working providers AddAvailable) -> TickConsumers() (consumers in
//   priority order call Consume, which is all-or-nothing: if not enough is left the consumer gets 0 and the amount is
//   added to _deferredConsumed; at the end _consumed += _deferredConsumed) -> hull.UpdateAllComponentWorkingStates().
//   RunResourceTick is also called outside the 0.25 s loop (ServerFinalInitialize, DC restore, un-eliminate...).
//
// Ours, only for Power pools of ships that have at least one CapacitorComponent:
//   Prefix TickConsumers (producers done, consumers not yet): offer D = sum over working capacitors of
//     min(capacity, charge / 0.25 s) as extra available power. Every peer does this from the charge it knows.
//   Postfix TickConsumers, SERVER ONLY:
//     realUsed  = AmountConsumed - _deferredConsumed   (what consumers actually got)
//     remaining = TotalAvailable - realUsed            (power nobody took)
//     drawn     = clamp(D - remaining, 0, D)           (what the capacitors really gave)
//     surplus   = max(0, remaining - D)                (reactor power nobody took -> stored)
//     Energy = power x dt, dt = real time since this bank's last counted tick (max 0.25 s), so the extra
//     off-loop RunResourceTick calls neither double-drain nor double-charge.
//   PeakQuantity / AverageQuantity (battle report) are sampled in TickProducers, before our prefix, so they stay
//   the reactor numbers.
//
// The pool -> ship map is rebuilt in a postfix on Ship.SpawnAndAllocateResources (it creates new pools each call).
// Charge lives on the CapacitorComponent itself, so rebuilding the map never resets it.

#nullable enable

using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mirror;
using Ships;
using UnityEngine;

namespace AndrakeCapacitor
{
    internal sealed class CapacitorBank
    {
        public readonly Ship Ship;
        public readonly List<CapacitorComponent> Caps;
        public readonly float[] Offered;
        public int OfferedTotal;
        public float LastTickTime = -1f;

        // sync bookkeeping (server)
        public readonly float[] LastSent;
        public float LastSendTime = -999f;

        public CapacitorBank(Ship ship, List<CapacitorComponent> caps)
        {
            Ship = ship;
            Caps = caps;
            Offered = new float[caps.Count];
            LastSent = new float[caps.Count];
            for (int i = 0; i < LastSent.Length; i++)
            {
                LastSent[i] = -1f; // force a first send
            }
        }
    }

    internal static class CapacitorPower
    {
        public const string PowerResourceName = "Power";

        // Vanilla ShipController.CoroutineInternalTick: new WaitForSeconds(0.25f).
        public const float TickSeconds = 0.25f;

        private static readonly ConditionalWeakTable<ResourcePool, CapacitorBank> _banks =
            new ConditionalWeakTable<ResourcePool, CapacitorBank>();

        internal static FieldInfo? DeferredConsumedField;

        private static bool _warnedPooled;

        // ------------------------------------------------------------------ Ship.SpawnAndAllocateResources postfix

        internal static void SpawnAndAllocateResourcesPostfix(Ship __instance)
        {
            try
            {
                BaseHull hull = __instance.Hull;
                if (hull == null)
                {
                    return;
                }
                List<CapacitorComponent> caps = hull.CollectComponents<CapacitorComponent>();
                if (caps.Count == 0)
                {
                    return; // not opted in: vanilla ship, nothing changes
                }
                foreach (IReadOnlyResourcePool pool in __instance.Resources)
                {
                    if (pool.ResourceName != PowerResourceName || !(pool is ResourcePool rp))
                    {
                        continue;
                    }
                    if (rp.Schedule != ResourceType.Schedule.Ticked && !_warnedPooled)
                    {
                        _warnedPooled = true;
                        Debug.LogWarning($"{ReactorCapacitorEntry.LogTag} Power is a {rp.Schedule} resource, not Ticked: capacitors will do nothing.");
                    }
                    _banks.Remove(rp);
                    _banks.Add(rp, new CapacitorBank(__instance, caps));
                }
            }
            catch (System.Exception e)
            {
                Debug.LogError($"{ReactorCapacitorEntry.LogTag} SpawnAndAllocateResources postfix failed: {e}");
            }
        }

        // ------------------------------------------------------------------ ResourcePool.TickConsumers prefix

        internal static void TickConsumersPrefix(ResourcePool __instance, out CapacitorBank? __state)
        {
            __state = null;
            try
            {
                if (!_banks.TryGetValue(__instance, out CapacitorBank bank) || bank.Ship == null)
                {
                    return;
                }
                float total = 0f;
                for (int i = 0; i < bank.Caps.Count; i++)
                {
                    CapacitorComponent c = bank.Caps[i];
                    float offer = 0f;
                    if (c != null && c.CanWork && c.Charge > 0f)
                    {
                        offer = Mathf.Min(c.Capacity, c.Charge / TickSeconds);
                    }
                    bank.Offered[i] = offer;
                    total += offer;
                }
                // Pool is int; round down so we never hand out more than is stored.
                bank.OfferedTotal = Mathf.FloorToInt(total);
                if (bank.OfferedTotal > 0)
                {
                    __instance.AddAvailable(bank.OfferedTotal);
                }
                __state = bank;
            }
            catch (System.Exception e)
            {
                Debug.LogError($"{ReactorCapacitorEntry.LogTag} TickConsumers prefix failed: {e}");
            }
        }

        // ------------------------------------------------------------------ ResourcePool.TickConsumers postfix

        internal static void TickConsumersPostfix(ResourcePool __instance, CapacitorBank? __state)
        {
            if (__state == null || !NetworkServer.active)
            {
                return; // clients never change the charge: the server's message does
            }
            try
            {
                CapacitorBank bank = __state;
                float now = Time.time;
                float dt = bank.LastTickTime < 0f ? TickSeconds : Mathf.Clamp(now - bank.LastTickTime, 0f, TickSeconds);
                bank.LastTickTime = now;

                int deferred = DeferredConsumedField != null ? (int)DeferredConsumedField.GetValue(__instance) : 0;
                int realUsed = __instance.AmountConsumed - deferred;
                int remaining = Mathf.Max(0, __instance.TotalAvailable - realUsed);
                int offered = bank.OfferedTotal;
                int drawn = Mathf.Clamp(offered - remaining, 0, offered);
                int surplus = Mathf.Max(0, remaining - offered);

                if (dt > 0f)
                {
                    // Discharge: split what was drawn by each capacitor's share of the offer.
                    if (drawn > 0)
                    {
                        float offerSum = 0f;
                        for (int i = 0; i < bank.Offered.Length; i++)
                        {
                            offerSum += bank.Offered[i];
                        }
                        if (offerSum > 0f)
                        {
                            float energy = drawn * dt;
                            for (int i = 0; i < bank.Caps.Count; i++)
                            {
                                CapacitorComponent c = bank.Caps[i];
                                if (c != null && bank.Offered[i] > 0f)
                                {
                                    c.SetCharge(c.Charge - energy * (bank.Offered[i] / offerSum));
                                }
                            }
                        }
                    }

                    // Charge: all surplus, no rate limit, fill working capacitors in socket order.
                    if (surplus > 0)
                    {
                        float energy = surplus * dt;
                        for (int i = 0; i < bank.Caps.Count && energy > 0f; i++)
                        {
                            CapacitorComponent c = bank.Caps[i];
                            if (c == null || !c.CanWork)
                            {
                                continue;
                            }
                            float take = Mathf.Min(energy, c.Capacity - c.Charge);
                            if (take > 0f)
                            {
                                c.SetCharge(c.Charge + take);
                                energy -= take;
                            }
                        }
                    }
                }

                CapacitorSync.ServerMaybeSend(bank, now);
            }
            catch (System.Exception e)
            {
                Debug.LogError($"{ReactorCapacitorEntry.LogTag} TickConsumers postfix failed: {e}");
            }
        }
    }
}
