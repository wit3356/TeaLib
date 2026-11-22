// HybridWarheadDescriptor
//
// One warhead, two modes, chosen at detonation time from what was actually hit:
//   - SmallCraft / Missile  -> blast fragmentation (copied from FragmentationWarheadDescriptor)
//   - everything else       -> impact cone         (copied from ImpactConeWarheadDescriptor)
//
// Design notes (see conversation):
//   * Subclasses BaseWarheadDescriptor directly. Wrapping other descriptor assets does NOT work,
//     because GetInstallInstance() clones per socket and children would never get a socket
//     (their _weightedSocketSize would always be 1).
//   * DetonateAtEndOfPath / DetonateOnTargetAcquisition are left at base defaults (false).
//     Those paths hand us a null collider and a pivot-centred hit, and null hitInfo/hitObject.
//   * Frag proximity fuze is spawned in FinalSetup, but ShouldFuzeOnTarget vetoes it on anything
//     that is not a small craft / missile, so ships are only ever hit by the cone on collision.
//   * The two modes need different IDamageCharacteristic values, so each gets its own small
//     nested object created per detonation (no mutable state on the ScriptableObject).
//
// Lines tagged VERIFY are assumptions I could not confirm from the code we have seen.
//
// Adjust the using directives if the compiler cannot find MunitionHitInfo, MunitionsHelpers,
// WeaponEffectSet, etc. (they were not visible in the decompiled headers).

using System.Collections.Generic;
using Game;
using Game.Sensors;
using Mirror;
using Munitions;
using Munitions.InstancedDamagers;
using Munitions.ModularMissiles;
using Munitions.ModularMissiles.Descriptors;
using Munitions.ModularMissiles.Descriptors.Warheads;
using Munitions.ModularMissiles.Runtime;
using UnityEngine;
using Utility;

namespace UniversalWarhead
{
  [CreateAssetMenu(fileName = "New Hybrid Missile Warhead", menuName = "Nebulous/Missiles/Warhead/Hybrid (Frag + Cone)")]
  public class HybridWarheadDescriptor : BaseWarheadDescriptor
  {
    // ------------------------------------------------------------------ general
    [Header("General")]
    [Tooltip("Multiplier on the normal warhead point cost. Covering both roles should cost extra.")]
    [SerializeField] private float _costMultiplier = 1.3f;
    [SerializeField] private WeaponEffectSet _effects;
    [Tooltip("After a frag blast, stop the engine from teleporting the missile to the contact point on the target.")]
    [SerializeField] private bool _keepMissileInPlaceOnBlast = true;
    [Tooltip("Logs which mode fired and distances. Turn on while testing, off for release.")]
    [SerializeField] private bool _debugLog = false;

    // ------------------------------------------------------------------ frag mode
    [Header("Frag mode (small craft / missiles)")]
    [SerializeField] private ScalingValue _blastRadius;
    [SerializeField] private ScalingValue _fragArmorDamage;
    [SerializeField] private ScalingValue _fragComponentDamage;
    [SerializeField] private float _armorDamageEffectSize = 1f;
    [Tooltip("Probability of damage vs -dot(missile velocity dir, target velocity dir). Set real values in the asset.")]
    [SerializeField] private AnimationCurve _probabilityCurve = new AnimationCurve(new Keyframe[2]
    {
      new Keyframe(0f, 1f),
      new Keyframe(50f, 0.25f)
    });
    [SerializeField] private AnimationCurve _targetSizeBonus = new AnimationCurve(new Keyframe[2]
    {
      new Keyframe(0f, 0f),
      new Keyframe(1f, 0f)
    });
    [SerializeField] private float _maxFuzingTriggerSize = 1f;
    [SerializeField] private float _partialDamageTargetSize = 0.5f;
    [SerializeField] private float _partialDamageOnFailedRoll = 0f;

    // ------------------------------------------------------------------ cone mode
    [Header("Cone mode (ships and everything else)")]
    [SerializeField] private ScalingValue _coneArmorDamage;
    [SerializeField] private ScalingValue _coneComponentDamage;
    [Tooltip("Armor hole size vs armor damage done.")]
    [SerializeField] private AnimationCurve _armorBrushRadius = new AnimationCurve(new Keyframe[2]
    {
      new Keyframe(0f, 1f),
      new Keyframe(5f, 5f)
    });
    [SerializeField] private float _heatPower = 1500f;
    [SerializeField] private float _maxDamagePerRay = 20f;
    [SerializeField] private int _maxRayCount = -1;
    [Tooltip("Half-angle in degrees (the stats block shows it doubled).")]
    [SerializeField] private float _rayConeAngle = 80f;
    [SerializeField] private float _rayLength = 4f;
    [SerializeField] private int _missedRayRetries = 0;
    [SerializeField] private float _randomEffectMultiplier = 1f;
    [SerializeField] private float _crewVulnerabilityMultiplier = 1f;

    // ------------------------------------------------------------------ scaled values
    public float BlastRadius => _blastRadius.GetValue(_weightedSocketSize);
    public float FragArmorDamage => _fragArmorDamage.GetValue(_weightedSocketSize);
    public float FragComponentDamage => _fragComponentDamage.GetValue(_weightedSocketSize);
    public float ConeArmorDamage => _coneArmorDamage.GetValue(_weightedSocketSize);
    public float ConeComponentDamage => _coneComponentDamage.GetValue(_weightedSocketSize);

    // Same cap logic as ImpactConeWarheadDescriptor, plus a guard so the ray limit
    // in MultiRayConeDamager can never divide by zero.
    private float DamagePerRay()
    {
      float perRay = Mathf.Max(_maxDamagePerRay, 0.01f);
      float comp = ConeComponentDamage;
      if (_maxRayCount > 0 && comp / perRay > _maxRayCount)
        perRay = comp / _maxRayCount;
      return perRay;
    }

    // ------------------------------------------------------------------ BaseWarheadDescriptor surface
    // UI/report values: show the stronger of the two modes.
    public override float ArmorPenetration => Mathf.Max(FragArmorDamage, ConeArmorDamage);
    public override float ComponentDamage => Mathf.Max(FragComponentDamage, ConeComponentDamage);
    public override float TotalComponentDamagePotential => ComponentDamage;

    public override float PointCost => base.PointCost * _costMultiplier;

    // DetonateAtEndOfPath / DetonateOnTargetAcquisition intentionally NOT overridden (false).

    protected override bool _showFractionalDamageInStats => true;

    public override string GetSummarySegment() => "Universal"; // short label shown in the missile summary line
    public override string GetDetailSummarySegment() => "Detonates as a proximity blast against small craft and missiles, and as a directional impact cone against ships.";

    public override WeaponEffectSet GetEffectSet(int setIndex) => _effects; // VERIFY: originals ignore the index too

    public override void GetWarheadStatsBlock(ref List<(string, string)> rows)
    {
      // Not calling base: it would show the Max() values with no mode context.
      rows.Add(("Vs small target", "Blast fragmentation"));
      rows.Add(("$MISSILESTAT_BLASTRADIUS", $"{BlastRadius * 10f:N0} $UNIT_METERS"));
      rows.Add(("Blast armor damage", $"{FragArmorDamage:N2}$UNIT_CENTIMETERS"));
      rows.Add(("Blast component damage", $"{FragComponentDamage:N2}$UNIT_HP"));
      rows.Add(("Vs ships", "Impact cone"));
      rows.Add(("$MISSILESTAT_BLASTANGLE", $"{_rayConeAngle * 2f} $UNIT_DEGREES"));
      rows.Add(("Cone armor damage", $"{ConeArmorDamage:N2}$UNIT_CENTIMETERS"));
      rows.Add(("Cone component damage", $"{ConeComponentDamage:N2}$UNIT_HP"));
      rows.Add(("$MISSILESTAT_DAMAGEPERFRAGMENT", $"{DamagePerRay():N1}"));
    }

    // ------------------------------------------------------------------ setup
    public override void FinalSetup(ModularMissile missile)
    {
      base.FinalSetup(missile); // adds RuntimeMissileWarhead with this descriptor
      float size = Mathf.Min(BlastRadius * 1.8f, _maxFuzingTriggerSize);
      missile.SpawnProximityFuze(new Vector3(size, size, size));
    }

    // ------------------------------------------------------------------ mode selection
    private static bool IsSmall(MunitionHitInfo hit)
    {
      if (hit == null || hit.HitObject == null)
        return false;
      ISensorTrackable t = hit.HitObject.transform.root.GetComponent<ISensorTrackable>();
      return t != null && (t.ContactType == ContactClassification.SmallCraft
                        || t.ContactType == ContactClassification.Missile);
    }

    // Called by ModularMissile.ProcessCollision before any detonation.
    // trigger == false (real collision): always allowed.
    // trigger == true  (proximity fuze) : only for small craft / missiles. Dropping the event
    //                                     lets the missile keep flying to the ship and use the cone.
    public override bool ShouldFuzeOnTarget(MunitionHitInfo hitInfo, bool trigger)
    {
      if (!trigger)
        return true;
      if (!IsSmall(hitInfo))
        return false;

      // Same probabilistic fuze roll as the frag warhead.
      IProxProbFuzeTrigger prox = hitInfo.HitObject.transform.root.GetComponent<IProxProbFuzeTrigger>();
      return prox == null || prox.Roll();
      // NOTE: the original also refuses to fuze on a small craft whose type differs from the
      // tracked target's type (_targetType). Dropped on purpose: that state is written on the
      // descriptor and may be shared between missiles of the same design.
    }

    // ------------------------------------------------------------------ detonation
    public override HitResult CollisionDetonate(RuntimeMissileWarhead runtime, IDamageable hitObject, MunitionHitInfo hitInfo)
    {
      return Dispatch(runtime, hitObject, hitInfo, out _);
    }

    public override HitResult TriggerDetonate(RuntimeMissileWarhead runtime, IDamageable hitObject, MunitionHitInfo hitInfo, out bool noVfx)
    {
      return Dispatch(runtime, hitObject, hitInfo, out noVfx);
    }

    private HitResult Dispatch(RuntimeMissileWarhead runtime, IDamageable hitObject, MunitionHitInfo hitInfo, out bool noVfx)
    {
      noVfx = false;

      // Null hitInfo/hitObject only come from the end-of-path / flight-time / no-target paths.
      if (hitInfo == null || hitObject == null)
        return HitResult.None;

      // Per-detonation guard. Nothing in ProcessCollision stops a fuze event followed by a
      // collision, so rely on the missile's own dead flag. VERIFY: IsDead is set (via _isDead)
      // after the first detonation returns, before a second physics event is processed.
      if (runtime.Missile.IsDead)
        return HitResult.None;

      if (IsSmall(hitInfo))
      {
        noVfx = true; // frag mode plays its own impact effect, like the original
        return DoBlast(runtime, hitInfo);
      }

      // Cone needs a real collider (acquisition detonation gives null).
      if (hitInfo.HitCollider == null)
        return HitResult.None;

      noVfx = false;
      return DoCone(runtime, hitObject, hitInfo);
    }

    // ---- frag mode
    private HitResult DoBlast(RuntimeMissileWarhead runtime, MunitionHitInfo hit)
    {
      ModularMissile missile = runtime.Missile;
      Vector3 n = hit.HitNormal;
      Quaternion rot = n.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(n) : Quaternion.identity;
      missile.DoImpactEffect(HitResult.Overpenetrated, runtime.transform.position, rot, (NetworkIdentity)null);

      FragDealer dealer = new FragDealer(this);
      HitResult result = HitResult.Stopped; // Stopped makes the missile die, as in the original
      float radius = BlastRadius;

      if (_debugLog)
        Debug.Log($"[Hybrid] BLAST on {hit.HitObject.name}; Point->missile {Vector3.Distance(hit.Point, runtime.transform.position):F2}, radius {radius:F2}");

      MunitionsHelpers.HitAllDamageableInArea(hit.Point, missile.transform.root.gameObject, radius, 524801,
        (Collider col, IDamageable damageable) =>
        {
          float chance;
          if (col.attachedRigidbody == null)
          {
            chance = 10f; // static geometry: always passes
          }
          else
          {
            Vector3 mv = missile.Velocity.normalized;
            Vector3 tv = col.attachedRigidbody.velocity.normalized;
            chance = _probabilityCurve.Evaluate(-Vector3.Dot(mv, tv)) + _targetSizeBonus.Evaluate(damageable.TargetSize);
          }

          dealer.RollPassed = UnityEngine.Random.value <= chance;
          if (!dealer.RollPassed && (_partialDamageOnFailedRoll <= 0f || damageable.TargetSize < _partialDamageTargetSize))
            return;

          HitResult r = damageable.DoDamage(hit, dealer, out float damageDone, out bool destroyed);
          if (r > result)
            result = r;
          if (r != HitResult.None)
            runtime.ReportDamageDone(r, damageDone, destroyed);
        });

      // The missile class moves a dead missile's body to hitInfo.Point after detonation.
      // For a proximity trigger that is the contact point on the target, so the missile
      // visually teleports to it. Point is no longer needed by the blast, so reset it to
      // the missile's own position to leave the wreck where it fuzed.
      if (_keepMissileInPlaceOnBlast)
        hit.Point = runtime.transform.position;

      return result;
    }

    // ---- cone mode
    private HitResult DoCone(RuntimeMissileWarhead runtime, IDamageable hitObject, MunitionHitInfo hit)
    {
      if (_debugLog)
        Debug.Log($"[Hybrid] CONE on {hit.HitObject.name}; per-ray {DamagePerRay():F1}, pool {ConeComponentDamage:F1}");

      MultiRayConeDamager damager = new MultiRayConeDamager(
        new ConeCharacteristic(this), DamagePerRay(), _rayConeAngle, retryCount: _missedRayRetries);

      HitResult res = hitObject.DoDamage(hit, damager, out float damageDone, out bool destroyed);
      runtime.ReportDamageDone(res, damageDone, destroyed);
      return res;
    }

    // ================================================================== nested damage objects
    // Both implement the interface members seen in the original descriptors. If the compiler
    // reports a missing member (IDamageCharacteristic / IDamageDealer), add it here, copying the
    // value from the matching original descriptor.

    /// <summary>Frag-mode dealer. One instance per detonation; holds the per-target roll.</summary>
    private sealed class FragDealer : IDamageDealer, IDamageCharacteristic
    {
      private readonly HybridWarheadDescriptor _o;
      public bool RollPassed;

      public FragDealer(HybridWarheadDescriptor owner) { _o = owner; }

      // IDamageCharacteristic
      public float ArmorPenetration => _o.FragArmorDamage;
      public float ComponentDamage => RollPassed ? _o.FragComponentDamage : _o.FragComponentDamage * _o._partialDamageOnFailedRoll;
      public float TotalComponentDamagePotential => _o.FragComponentDamage;
      public float OverpenetrationDamageMultiplier => 1f;
      public float? MaxPenetrationDepth => null;
      public bool NeverOverpen => true;
      public float DamageBrushSize => _o._armorDamageEffectSize;
      public float HeatDamage => 0f;
      public float RandomEffectMultiplier => 0f;
      public float CrewVulnerabilityMultiplier => 0f;
      public bool NeverCrit => false;
      public bool IgnoreEffectiveThickness => true;
      public bool NeverRicochet => true;
      public bool AlwaysSpreadThroughStructure => false;

      // IDamageDealer
      public bool HasComponentDamageCapacityRemaining => false;

      public bool GetComponentHits(Vector3 hitPosition, Vector3 penDirection, float penDistance, HitResult hitRes,
                                   ref ISubDamageable[] hits, out int hitCount)
      {
        hitCount = 0;
        return false;
      }

      public int DamageComponents(IDamageable parent, IEnumerable<ISubDamageable> parts, MunitionHitInfo hitInfo,
                                  HitResult hitRes, out float damageDone)
      {
        if (hitRes == HitResult.Penetrated)
          return MunitionsHelpers.SpreadDamageToPartsEvenly(
            (IDamageCharacteristic)this, hitInfo, parts, parent.ApplyDamageReduction(ComponentDamage), false, out damageDone);
        damageDone = 0f;
        return 0;
      }

      public void ConsumeArmorPenetrationCapacity(float damage) { }
    }

    /// <summary>Cone-mode characteristic, handed to MultiRayConeDamager.</summary>
    private sealed class ConeCharacteristic : IDamageCharacteristic
    {
      private readonly HybridWarheadDescriptor _o;

      public ConeCharacteristic(HybridWarheadDescriptor owner) { _o = owner; }

      public float ArmorPenetration => _o.ConeArmorDamage;
      // MultiRayConeDamager sizes its damage pool from this once, in its constructor.
      public float ComponentDamage => _o.ConeComponentDamage;
      public float TotalComponentDamagePotential => _o.ConeComponentDamage;
      public float OverpenetrationDamageMultiplier => 1f;
      public float? MaxPenetrationDepth => _o._rayLength;
      public bool NeverOverpen => true;
      public float DamageBrushSize => _o._armorBrushRadius.Evaluate(ArmorPenetration);
      public float HeatDamage => _o._heatPower;
      public float RandomEffectMultiplier => _o._randomEffectMultiplier;
      public float CrewVulnerabilityMultiplier => _o._crewVulnerabilityMultiplier;
      public bool NeverCrit => false;
      public bool IgnoreEffectiveThickness => true;
      public bool NeverRicochet => true;
      public bool AlwaysSpreadThroughStructure => false;
    }
  }
}
