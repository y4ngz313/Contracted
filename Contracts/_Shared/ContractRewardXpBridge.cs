using System;
using System.Reflection;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Whether Y4NGZUpgrades can pay contract reward XP now, read by reflection from its public
    /// <see cref="ApiTypeName"/>: a constant <see cref="VersionFieldName"/> equal to <see cref="Version"/> and a
    /// parameterless static <see cref="CanAwardMethodName"/> returning bool. Until the type is found every call looks
    /// again; a found type settles the binding once. Unity- and BepInEx-free, so a .NET suite compiles it.
    /// </summary>
    internal sealed class ContractRewardXpBridge
    {
        internal const string ApiTypeName = "Y4NGZUpgrades.ProgressionApi";
        internal const string VersionFieldName = "ContractRewardXpVersion";
        internal const string CanAwardMethodName = "CanAwardContractRewardXp";
        internal const int Version = 1;

        private const BindingFlags AnyMember =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

        private readonly Func<Type> _findApiType;
        private readonly Action<string> _shapeChanged;
        private readonly Action<Exception> _payCheckFailed;
        private bool _settled;
        private Func<bool> _canAward;

        /// <param name="findApiType">The API type, or null while it is not loaded.</param>
        /// <param name="shapeChanged">Called once with the expected member when the type holds one of another shape or version.</param>
        /// <param name="payCheckFailed">Called with each exception the bound capability throws.</param>
        internal ContractRewardXpBridge(Func<Type> findApiType, Action<string> shapeChanged, Action<Exception> payCheckFailed)
        {
            _findApiType = findApiType;
            _shapeChanged = shapeChanged;
            _payCheckFailed = payCheckFailed;
        }

        /// <summary>
        /// What the bound capability answers. False while no type is found, for a type without either member (too old,
        /// no callback), for a member of another shape or version (one <c>shapeChanged</c> call, then false for good)
        /// and for a call that throws (<c>payCheckFailed</c>; the next call asks again).
        /// </summary>
        internal bool CanPay()
        {
            if (!_settled)
            {
                Type apiType = _findApiType();
                if (apiType == null)
                    return false;
                _settled = true;
                _canAward = Bind(apiType);
            }

            if (_canAward == null)
                return false;
            try
            {
                return _canAward();
            }
            catch (Exception ex)
            {
                _payCheckFailed?.Invoke(ex);
                return false;
            }
        }

        /// <summary>
        /// The reward XP rule of a contract effect host: paid only when <paramref name="settleMayPay"/> (the settle is
        /// the one allowed to pay), <see cref="CanPay"/> answers yes and <paramref name="publish"/> sent at least one
        /// copy. A settle that may not pay asks neither Y4NGZUpgrades nor <paramref name="publish"/>, and one
        /// Y4NGZUpgrades cannot serve never publishes.
        /// </summary>
        internal bool Pay(bool settleMayPay, string actionId, int amount, Func<string, int, bool> publish) =>
            settleMayPay && CanPay() && publish(actionId, amount);

        private Func<bool> Bind(Type apiType)
        {
            FieldInfo version = apiType.GetField(VersionFieldName, AnyMember);
            if (version == null && apiType.GetMember(CanAwardMethodName, MemberTypes.Method, AnyMember).Length == 0)
                return null;

            MethodInfo canAward = apiType.GetMethod(CanAwardMethodName,
                BindingFlags.Public | BindingFlags.Static | BindingFlags.ExactBinding, null, Type.EmptyTypes, null);
            string expected = null;
            if (version == null || !version.IsPublic || !version.IsStatic || !version.IsLiteral
                || version.FieldType != typeof(int) || (int)version.GetRawConstantValue() != Version)
                expected = $"public const int {ApiTypeName}.{VersionFieldName} = {Version}";
            else if (canAward == null || canAward.ReturnType != typeof(bool))
                expected = $"public static bool {ApiTypeName}.{CanAwardMethodName}()";

            if (expected == null)
                return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), canAward);
            _shapeChanged?.Invoke(expected);
            return null;
        }
    }
}
