using System;
using System.Reflection;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>
    /// The lookup <see cref="BlacksiteUpgradesWeaponBridge"/> and <see cref="BlacksiteCourierDroneLink"/>
    /// share: a throttled scan of the loaded assemblies for the pack's API type by its namespace-qualified
    /// name, a check of its <c>ProtocolVersion</c> FIELD against the one protocol the bridge was written
    /// against, and a permanent inert latch that says once why the bridge stays off. Each bridge hands in
    /// its own names, cadence, try budget and texts, and binds its own members once <see cref="Find"/>
    /// answers. Unity- and BepInEx-free, so tests/BlacksiteCourierDroneBridgeChecks compiles it on .NET.
    /// </summary>
    internal sealed class BlacksiteSoftBridgeResolver
    {
        private const string LogPrefix = "[MoonContracts.Blacksite] ";

        private readonly string _apiTypeFullName;
        private readonly string _apiName;
        private readonly string[] _candidates;
        private readonly bool _nameEveryMatch;
        private readonly string _loadedVerb;
        private readonly int _protocol;
        private readonly float _retrySeconds;
        private readonly int _maximumAttempts;
        private readonly string _feature;
        private readonly string _absent;
        private readonly string _budgetSpent;
        private readonly Action<string> _info;
        private readonly Action<string> _warning;
        private readonly Action _onInert;

        private float _nextAttemptAt = float.NegativeInfinity;
        private int _attempts;
        private bool _scanFailureLogged;

        /// <param name="candidates">Assemblies scanned first, by simple name and in this order.</param>
        /// <param name="nameEveryMatch">True: every loaded candidate assembly is visited and named, joined by
        /// " and ", even after the type is found. False: the scan returns at the first hit and names a loaded
        /// candidate once.</param>
        /// <param name="loadedVerb">Follows the loaded candidate names in the inert reason when none carries the type.</param>
        /// <param name="feature">The subject of the "not bound yet" and "stays off" lines.</param>
        /// <param name="absent">Why the first miss with no candidate loaded is not bound yet.</param>
        /// <param name="budgetSpent">The inert reason once <paramref name="maximumAttempts"/> lookups missed with no candidate loaded.</param>
        /// <param name="info">Info sink; this class adds the Blacksite prefix here and to <paramref name="warning"/>.</param>
        /// <param name="onInert">Clears the bridge's bindings when it latches inert.</param>
        internal BlacksiteSoftBridgeResolver(
            string apiTypeFullName, string[] candidates, bool nameEveryMatch, string loadedVerb, int protocol,
            float retrySeconds, int maximumAttempts, string feature, string absent, string budgetSpent,
            Action<string> info, Action<string> warning, Action onInert)
        {
            _apiTypeFullName = apiTypeFullName;
            _apiName = apiTypeFullName.Substring(apiTypeFullName.LastIndexOf('.') + 1);
            _candidates = candidates;
            _nameEveryMatch = nameEveryMatch;
            _loadedVerb = loadedVerb;
            _protocol = protocol;
            _retrySeconds = retrySeconds;
            _maximumAttempts = maximumAttempts;
            _feature = feature;
            _absent = absent;
            _budgetSpent = budgetSpent;
            _info = info;
            _warning = warning;
            _onInert = onInert;
        }

        /// <summary>The bridge has given up for the session. Nothing resets it.</summary>
        internal bool IsInert { get; private set; }

        /// <summary>Whether the retry window has passed; when it has, the next one opens from <paramref name="now"/>.</summary>
        internal bool Due(float now)
        {
            if (now < _nextAttemptAt)
                return false;
            _nextAttemptAt = now + _retrySeconds;
            return true;
        }

        /// <summary>
        /// One counted lookup: the API type when a loaded assembly exposes it at the bridge's protocol, else
        /// null. A settled answer latches inert first: a candidate loaded without the type, the try budget
        /// spent, or a <c>ProtocolVersion</c> that is unreadable or different.
        /// </summary>
        internal Type Find(Func<Assembly[]> loadedAssemblies)
        {
            Type apiType = Scan(loadedAssemblies, out string loaded);
            if (apiType == null)
            {
                _attempts++;
                if (loaded != null)
                {
                    // A loaded assembly already carries every type it will ever have, so a candidate
                    // present without the API is a settled answer, not a race: the installed pack
                    // predates the API, or has moved it somewhere this build does not know to look.
                    // Waiting out the budget would only delay the line.
                    GoInert($"{loaded} {_loadedVerb}, but no loaded assembly exposes {_apiTypeFullName}");
                }
                else if (_attempts >= _maximumAttempts)
                {
                    GoInert(_budgetSpent);
                }
                else if (_attempts == 1)
                {
                    // Said once, at the first miss, so a session without the pack still records the
                    // fact even when nothing asks long enough to exhaust the budget above.
                    Info($"{_feature} not bound yet: {_absent}; it stays off after {_maximumAttempts} throttled lookups.");
                }
                return null;
            }

            if (!TryReadProtocolVersion(apiType, out int protocol))
                GoInert($"{_apiName} exposes no readable ProtocolVersion");
            else if (protocol != _protocol)
                GoInert($"{_apiName} speaks protocol {protocol}, this build understands only {_protocol}");
            else
                return apiType;
            return null;
        }

        /// <summary>Latches inert for the session: the bridge clears its bindings and one Info line says why.</summary>
        internal void GoInert(string reason)
        {
            if (IsInert)
                return;
            IsInert = true;
            _onInert();
            Info($"{_feature} stays off: {reason}.");
        }

        internal void Info(string message) => _info?.Invoke(LogPrefix + message);

        internal void Warning(string message) => _warning?.Invoke(LogPrefix + message);

        /// <summary>
        /// Locate the API among the assemblies actually loaded, never through the loader: the candidates by
        /// simple name first, then everything else in case the type moves again. <paramref name="loaded"/>
        /// names the candidate assemblies that are present, or is null when none is, whether or not one of
        /// them carried the type.
        /// </summary>
        private Type Scan(Func<Assembly[]> loadedAssemblies, out string loaded)
        {
            loaded = null;
            try
            {
                Assembly[] assemblies = loadedAssemblies();
                Type found = null;
                foreach (string candidate in _candidates)
                {
                    for (int i = 0; i < assemblies.Length; i++)
                    {
                        if (!HasSimpleName(assemblies[i], candidate))
                            continue;
                        if (loaded == null)
                            loaded = candidate;
                        else if (_nameEveryMatch)
                            loaded += " and " + candidate;
                        if (found == null)
                            found = assemblies[i].GetType(_apiTypeFullName, throwOnError: false);
                        if (found != null && !_nameEveryMatch)
                            return found;
                    }
                }
                if (found != null)
                    return found;

                for (int i = 0; i < assemblies.Length; i++)
                {
                    Type type = assemblies[i].GetType(_apiTypeFullName, throwOnError: false);
                    if (type != null)
                        return type;
                }
            }
            catch (Exception e)
            {
                if (!_scanFailureLogged)
                {
                    _scanFailureLogged = true;
                    Warning($"Scanning loaded assemblies for {_apiTypeFullName} threw: {e}. Logged once.");
                }
            }

            return null;
        }

        /// <summary>Simple-name match without allocating an <see cref="AssemblyName"/>: a full name
        /// is the simple name followed by a comma and the version tuple.</summary>
        private static bool HasSimpleName(Assembly assembly, string simpleName)
        {
            string fullName = assembly.FullName;
            return fullName != null
                && fullName.Length > simpleName.Length
                && fullName[simpleName.Length] == ','
                && string.CompareOrdinal(fullName, 0, simpleName, 0, simpleName.Length) == 0;
        }

        private static bool TryReadProtocolVersion(Type apiType, out int protocol)
        {
            protocol = 0;
            try
            {
                FieldInfo field = apiType.GetField(
                    "ProtocolVersion",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (field == null)
                    return false;

                object value = field.IsLiteral ? field.GetRawConstantValue() : field.GetValue(null);
                if (!(value is int version))
                    return false;

                protocol = version;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
