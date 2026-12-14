using System;
using System.Reflection;
using UnityEngine;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>
    /// The exact shape of <c>CourierDroneApi.TryGetDrone</c>. Four outs, so no <c>Func</c> can
    /// bind it and it needs a delegate type of its own.
    /// </summary>
    internal delegate bool BlacksiteCourierDroneQuery(out Vector3 position, out bool inside, out int health, out int maxHealth);

    /// <summary>
    /// The Unity- and BepInEx-free half of <see cref="BlacksiteCourierDroneBridge"/>. It finds
    /// <c>Y4NGZUpgrades.Patches.CourierDroneApi</c> among the assemblies it is handed, reads its
    /// <c>ProtocolVersion</c> FIELD, binds its five members by exact signature as typed delegates (no
    /// <c>MethodInfo.Invoke</c> on the per-perception path), and makes every call through them with a
    /// neutral answer on any failure. The clock, the frame number, the plugin probe and the log sink
    /// are the caller's, so tests/BlacksiteCourierDroneBridgeChecks drives this class on plain .NET
    /// with stub Unity types; the bridge adds nothing but those four inputs.
    ///
    /// The throttled lookup, the protocol check and the permanent inert latch, once the pack is settled
    /// as absent or as speaking a protocol this build does not understand, are
    /// <see cref="BlacksiteSoftBridgeResolver"/>'s, shared with <see cref="BlacksiteUpgradesWeaponBridge"/>.
    /// All five members are required: a pack missing one of them is not one this build was written
    /// against, and guessing is worse than doing nothing.
    /// </summary>
    internal sealed class BlacksiteCourierDroneLink
    {
        /// <summary>Namespace-qualified only, never assembly-qualified: the loaded assemblies are scanned.</summary>
        internal const string ApiTypeFullName = "Y4NGZUpgrades.Patches.CourierDroneApi";

        /// <summary>The assembly that ships the API. Scanned first; its presence without the type is a settled answer.</summary>
        internal const string CandidateAssemblyName = "Y4NGZUpgrades";

        /// <summary>The only protocol this build was written against.</summary>
        internal const int SupportedProtocolVersion = 1;

        internal const float ResolveRetryIntervalSeconds = 2f;

        /// <summary>
        /// How many throttled lookups may miss, with the candidate assembly not loaded, before the link
        /// gives up for good. A count of calls that passed the throttle, not of wall-clock time, exactly
        /// as <see cref="BlacksiteUpgradesWeaponBridge"/> counts its own.
        /// </summary>
        internal const int MaximumResolveAttempts = 15;

        private readonly BlacksiteSoftBridgeResolver _resolver;

        private BlacksiteCourierDroneQuery _tryGetDrone;
        private Func<bool> _isTargetable;
        private Func<int, EnemyAI, bool> _tryDamage;
        private Func<Transform> _hitboxOrNull;
        private Func<EnemyAI, bool> _hasRecentlyAttacked;

        private bool _bound;
        private bool _callFailureLogged;

        // The once-per-frame snapshot. Every living member of every squad asks on each perception pass,
        // and the answer cannot change inside one frame except through TryDamage, which drops it.
        private int _droneFrame = int.MinValue;
        private bool _droneFound;
        private Vector3 _dronePosition;
        private bool _droneInside;
        private int _droneHealth;
        private int _droneMaxHealth;
        private int _targetableFrame = int.MinValue;
        private bool _targetable;
        private int _hitboxFrame = int.MinValue;
        private Transform _hitbox;

        internal BlacksiteCourierDroneLink(Action<string> info, Action<string> warning)
        {
            _resolver = new BlacksiteSoftBridgeResolver(
                ApiTypeFullName, new[] { CandidateAssemblyName }, nameEveryMatch: false, loadedVerb: "is loaded",
                SupportedProtocolVersion, ResolveRetryIntervalSeconds, MaximumResolveAttempts, feature: "Courier drone targeting",
                absent: $"{CandidateAssemblyName} is not loaded",
                budgetSpent: $"{CandidateAssemblyName} did not load within {MaximumResolveAttempts} throttled lookups",
                info, warning, ClearBindings);
        }

        /// <summary>The pack is present, speaks protocol 1 and every member is bound.</summary>
        internal bool IsBound => _bound;

        /// <summary>The link has given up for the session: every member answers neutrally from now on.</summary>
        internal bool IsPermanentlyInert => _resolver.IsInert;

        /// <summary>
        /// One throttled resolution step. <paramref name="packPresent"/> is asked once per step that
        /// passes the throttle; an absent pack latches the link inert at once. Returns whether the
        /// link is bound.
        /// </summary>
        internal bool Resolve(float now, Func<bool> packPresent, Func<Assembly[]> loadedAssemblies)
        {
            if (_bound)
                return true;
            if (_resolver.IsInert || !_resolver.Due(now))
                return false;

            bool present;
            try
            {
                present = packPresent();
            }
            catch (Exception e)
            {
                _resolver.GoInert($"asking whether Y4NGZ Upgrades is loaded threw {e.GetType().Name}");
                return false;
            }
            if (!present)
            {
                _resolver.GoInert("Y4NGZ Upgrades is not loaded");
                return false;
            }

            Type apiType = _resolver.Find(loadedAssemblies);
            if (apiType == null)
                return false;

            if (!TryBind(apiType, out string missing))
            {
                _resolver.GoInert($"CourierDroneApi has no '{missing}' with the expected signature");
                return false;
            }

            _bound = true;
            _resolver.Info($"Y4NGZ Upgrades courier drone bound ({apiType.Assembly.GetName().Name}); Blacksite soldiers can see, shoot and destroy it.");
            return true;
        }

        /// <summary>The drone's snapshot for <paramref name="frame"/>; false and zero outs when there is none.</summary>
        internal bool TryGetDrone(int frame, out Vector3 position, out bool inside, out int health, out int maxHealth)
        {
            if (_bound && frame != _droneFrame)
            {
                _droneFrame = frame;
                try
                {
                    _droneFound = _tryGetDrone(out _dronePosition, out _droneInside, out _droneHealth, out _droneMaxHealth);
                }
                catch (Exception e)
                {
                    _droneFound = false;
                    ReportCallFailure("TryGetDrone", e);
                }
                if (!_droneFound)
                    ClearDroneSnapshot();
            }
            position = _dronePosition;
            inside = _droneInside;
            health = _droneHealth;
            maxHealth = _droneMaxHealth;
            return _droneFound;
        }

        internal bool IsTargetable(int frame)
        {
            if (_bound && frame != _targetableFrame)
            {
                _targetableFrame = frame;
                try
                {
                    _targetable = _isTargetable();
                }
                catch (Exception e)
                {
                    _targetable = false;
                    ReportCallFailure("IsTargetable", e);
                }
            }
            return _targetable;
        }

        internal Transform HitboxOrNull(int frame)
        {
            if (_bound && frame != _hitboxFrame)
            {
                _hitboxFrame = frame;
                try
                {
                    _hitbox = _hitboxOrNull();
                }
                catch (Exception e)
                {
                    _hitbox = null;
                    ReportCallFailure("HitboxOrNull", e);
                }
            }
            return _hitbox;
        }

        /// <summary>
        /// The pack's own host-authoritative damage path. Never cached, and it drops the frame's
        /// snapshot so the next read sees the health, the death and the hitbox the hit left behind.
        /// </summary>
        internal bool TryDamage(int damage, EnemyAI source)
        {
            if (!_bound)
                return false;
            bool applied;
            try
            {
                applied = _tryDamage(damage, source);
            }
            catch (Exception e)
            {
                applied = false;
                ReportCallFailure("TryDamage", e);
            }
            _droneFrame = _targetableFrame = _hitboxFrame = int.MinValue;
            return applied;
        }

        /// <summary>The drone's own attack mark on <paramref name="enemy"/> (its ~8 s window). Per enemy, never cached.</summary>
        internal bool HasRecentlyAttacked(EnemyAI enemy)
        {
            if (!_bound)
                return false;
            try
            {
                return _hasRecentlyAttacked(enemy);
            }
            catch (Exception e)
            {
                ReportCallFailure("HasRecentlyAttacked", e);
                return false;
            }
        }

        private bool TryBind(Type apiType, out string missing)
        {
            missing = null;
            try
            {
                _tryGetDrone = Bind<BlacksiteCourierDroneQuery>(apiType, "TryGetDrone",
                    typeof(Vector3).MakeByRefType(), typeof(bool).MakeByRefType(),
                    typeof(int).MakeByRefType(), typeof(int).MakeByRefType());
                _isTargetable = Bind<Func<bool>>(apiType, "IsTargetable");
                _tryDamage = Bind<Func<int, EnemyAI, bool>>(apiType, "TryDamage", typeof(int), typeof(EnemyAI));
                _hitboxOrNull = Bind<Func<Transform>>(apiType, "HitboxOrNull");
                _hasRecentlyAttacked = Bind<Func<EnemyAI, bool>>(apiType, "HasRecentlyAttacked", typeof(EnemyAI));
            }
            catch (Exception e)
            {
                missing = e.GetType().Name;
                ClearBindings();
                return false;
            }

            missing = _tryGetDrone == null ? "TryGetDrone"
                : _isTargetable == null ? "IsTargetable"
                : _tryDamage == null ? "TryDamage"
                : _hitboxOrNull == null ? "HitboxOrNull"
                : _hasRecentlyAttacked == null ? "HasRecentlyAttacked"
                : null;
            if (missing == null)
                return true;
            ClearBindings();
            return false;
        }

        /// <summary>
        /// A public static method with exactly these parameter types (ExactBinding: the default binder
        /// would otherwise accept an <c>object</c> parameter for an <c>EnemyAI</c> one) and exactly the
        /// delegate's return type, bound as <typeparamref name="T"/>; null when there is none.
        /// </summary>
        private static T Bind<T>(Type apiType, string name, params Type[] parameters) where T : Delegate
        {
            MethodInfo method = apiType.GetMethod(
                name,
                BindingFlags.Public | BindingFlags.Static | BindingFlags.ExactBinding,
                binder: null,
                types: parameters,
                modifiers: null);
            if (method == null || method.ReturnType != typeof(T).GetMethod("Invoke").ReturnType)
                return null;
            return Delegate.CreateDelegate(typeof(T), method, throwOnBindFailure: false) as T;
        }

        private void ClearBindings()
        {
            _tryGetDrone = null;
            _isTargetable = null;
            _tryDamage = null;
            _hitboxOrNull = null;
            _hasRecentlyAttacked = null;
        }

        private void ClearDroneSnapshot()
        {
            _dronePosition = default;
            _droneInside = false;
            _droneHealth = 0;
            _droneMaxHealth = 0;
        }

        /// <summary>One line for the session: a call that fails once on a per-perception path fails every pass.</summary>
        private void ReportCallFailure(string member, Exception e)
        {
            if (_callFailureLogged)
                return;
            _callFailureLogged = true;
            _resolver.Warning($"CourierDroneApi.{member} threw: {e}. Logged once.");
        }
    }
}
