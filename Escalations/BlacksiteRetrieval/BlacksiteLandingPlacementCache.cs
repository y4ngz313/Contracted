using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using Y4NGZCompany.Core;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    // #1788: only normal-completion seals are reusable; the search owns their proofs.
    internal enum BlacksiteLandingSealMode { Ground = 0, HoverClear = 1, HoverObstructed = 2 }

    internal struct BlacksiteLandingCandidate
    {
        internal BlacksiteLandingSealMode Mode;
        internal Vector3 Site;
        internal int Heading;
        internal int PoseHeight;
        internal Vector3 Entrance;
        internal string[] Proofs;
    }

    internal readonly struct BlacksiteLandingCacheKey
    {
        internal BlacksiteLandingCacheKey(string sceneName, int levelId, int members, Vector3 crewShip, float footToDeck)
        {
            SceneName = sceneName ?? string.Empty;
            LevelId = levelId;
            Members = members;
            Text = SceneName + "|" + levelId.ToString(CultureInfo.InvariantCulture)
                + "|m" + members.ToString(CultureInfo.InvariantCulture)
                + "|ship=" + Bucket(crewShip.x) + "," + Bucket(crewShip.y) + "," + Bucket(crewShip.z)
                + "|ftd=" + Bucket(footToDeck);
        }

        internal string SceneName { get; }
        internal int LevelId { get; }
        internal int Members { get; }
        internal string Text { get; }

        // #1788: nearby crew-ship/datum measurements share quarter-metre buckets, not exact floats.
        private static string Bucket(float value) => float.IsNaN(value) ? "nan"
            : ((int)Math.Round(value / .25)).ToString(CultureInfo.InvariantCulture);
    }

    internal readonly struct BlacksiteLandingCacheHeader
    {
        internal const int SchemaVersion = 1;
        internal BlacksiteLandingCacheHeader(string pluginVersion, string shipBundleHash, int landingPolicyVersion)
        {
            PluginVersion = pluginVersion;
            ShipBundleHash = shipBundleHash;
            LandingPolicyVersion = landingPolicyVersion;
        }

        internal string PluginVersion { get; }
        internal string ShipBundleHash { get; }
        internal int LandingPolicyVersion { get; }
    }

    internal sealed class BlacksiteLandingCacheEntry
    {
        internal BlacksiteLandingCacheKey Key;
        internal BlacksiteLandingCandidate Candidate;
        internal BlacksiteLandingPlan Plan;
        internal float RouteMetres, LipNavGap;
        internal int SearchSlices;
        internal float SearchWorkSeconds;
    }

    internal enum BlacksiteLandingCacheLookup { Disabled = 0, Miss = 1, Candidate = 2 }

    // #1788: a host-owned, lazy disk mirror. Unity/BepInEx lifetime and proof decisions stay outside it.
    internal sealed class BlacksiteLandingPlacementCache
    {
        private readonly BlacksiteLandingCacheHeader _header;
        private readonly Action<string> _warn;
        private readonly Dictionary<string, BlacksiteLandingCacheEntry> _entries =
            new Dictionary<string, BlacksiteLandingCacheEntry>(StringComparer.Ordinal);
        private bool _loaded;
        private string _loadReason = "no-entry";

        internal BlacksiteLandingPlacementCache(string path, BlacksiteLandingCacheHeader header, Action<string> warn)
        {
            Path = path;
            _header = header;
            _warn = warn;
        }

        internal string Path { get; }

        internal BlacksiteLandingCacheLookup Lookup(bool enabled, in BlacksiteLandingCacheKey key,
            out BlacksiteLandingCacheEntry entry, out string reason)
        {
            entry = null;
            if (Disabled(enabled, out reason)) return BlacksiteLandingCacheLookup.Disabled;
            EnsureLoaded();
            if (key.Text != null && _entries.TryGetValue(key.Text, out entry))
            {
                reason = "entry";
                return BlacksiteLandingCacheLookup.Candidate;
            }
            reason = _loadReason;
            return BlacksiteLandingCacheLookup.Miss;
        }

        internal bool TryStore(bool enabled, BlacksiteLandingCacheEntry entry, bool found, bool boundHit, out string reason)
        {
            if (Disabled(enabled, out reason)) return false;
            if (!found) { reason = "not-found"; return false; }
            if (boundHit) { reason = "bound"; return false; }
            EnsureLoaded();
            try
            {
                // #1788: publish the mirror change only after the atomic replacement succeeds.
                WriteAtomic(WriteFile(entry));
                _entries[entry.Key.Text] = entry;
                _loadReason = "no-entry";
                reason = "written";
                return true;
            }
            catch (Exception ex)
            {
                Warn($"[MoonContracts.Blacksite] Landing placement cache write failed path={Path}: {ex.Message}");
                reason = "unreadable";
                return false;
            }
        }

        private bool Disabled(bool enabled, out string reason)
        {
            reason = !enabled ? "config-off"
                : string.IsNullOrEmpty(_header.ShipBundleHash) ? "bundle-hash-unavailable" : null;
            return reason != null;
        }

        private void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!Y4NGZJson.TryParse(File.ReadAllText(Path), out var root, out string error))
                    throw new FormatException(error);
                var header = RequireObject(root.GetValue("header"));
                if (ReadInt(header, "schema") != BlacksiteLandingCacheHeader.SchemaVersion)
                    _loadReason = "header-schema";
                else if (!string.Equals(ReadString(header, "pluginVersion"), _header.PluginVersion, StringComparison.Ordinal))
                    _loadReason = "header-plugin-version";
                else if (!string.Equals(ReadString(header, "shipBundleSha256"), _header.ShipBundleHash, StringComparison.Ordinal))
                    _loadReason = "header-bundle-hash";
                else if (ReadInt(header, "landingPolicyVersion") != _header.LandingPolicyVersion)
                    _loadReason = "header-policy-version";
                else
                {
                    var entries = RequireArray(root.GetValue("entries"));
                    for (int i = 0; i < entries.Count; i++)
                    {
                        var entry = ReadEntry(RequireObject(entries.Items[i]));
                        _entries.Add(entry.Key.Text, entry);
                    }
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex)
            {
                // #1788: one malformed entry invalidates the whole file, never a partly loaded cache.
                _entries.Clear();
                _loadReason = "unreadable";
                Warn($"[MoonContracts.Blacksite] Landing placement cache unreadable path={Path}: {ex.Message}");
            }
        }

        private void Warn(string message)
        {
            // #1788: even a failing log sink must not throw into the landing job.
            try { _warn?.Invoke(message); }
            catch (Exception) { }
        }

        private string WriteFile(BlacksiteLandingCacheEntry replacement)
        {
            var root = new Y4NGZJsonObject();
            var header = root.SetObject("header");
            header.SetInt("schema", BlacksiteLandingCacheHeader.SchemaVersion);
            header.SetString("pluginVersion", _header.PluginVersion);
            header.SetString("shipBundleSha256", _header.ShipBundleHash);
            header.SetInt("landingPolicyVersion", _header.LandingPolicyVersion);
            var entries = root.SetArray("entries");
            foreach (var pair in _entries)
                if (!string.Equals(pair.Key, replacement.Key.Text, StringComparison.Ordinal))
                    WriteEntry(entries.AddObject(), pair.Value);
            WriteEntry(entries.AddObject(), replacement);
            return Y4NGZJson.Write(root);
        }

        private void WriteAtomic(string text)
        {
            string destination = System.IO.Path.GetFullPath(Path);
            string directory = System.IO.Path.GetDirectoryName(destination);
            Directory.CreateDirectory(directory);
            string temp = System.IO.Path.Combine(directory,
                System.IO.Path.GetFileName(destination) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                if (File.Exists(destination)) File.Replace(temp, destination, null);
                else File.Move(temp, destination);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        private static void WriteEntry(Y4NGZJsonObject json, BlacksiteLandingCacheEntry entry)
        {
            json.SetString("key", entry.Key.Text);
            json.SetString("sceneName", entry.Key.SceneName);
            json.SetInt("levelId", entry.Key.LevelId);
            json.SetInt("members", entry.Key.Members);
            json.SetInt("mode", (int)entry.Candidate.Mode);
            WriteStrings(json, "proofs", entry.Candidate.Proofs);
            var candidate = json.SetObject("candidate");
            WriteVector(candidate, "site", entry.Candidate.Site);
            candidate.SetInt("heading", entry.Candidate.Heading);
            candidate.SetInt("poseHeight", entry.Candidate.PoseHeight);
            WriteVector(candidate, "entrance", entry.Candidate.Entrance);
            var plan = json.SetObject("plan");
            WriteVector(plan, "origin", entry.Plan.Origin);
            var rotation = plan.SetObject("rotation");
            WriteFloat(rotation, "x", entry.Plan.Rotation.x);
            WriteFloat(rotation, "y", entry.Plan.Rotation.y);
            WriteFloat(rotation, "z", entry.Plan.Rotation.z);
            WriteFloat(rotation, "w", entry.Plan.Rotation.w);
            var access = plan.SetObject("access");
            WriteVectors(access, "groundRoute", entry.Plan.Access.GroundRoute);
            access.SetBool("hover", entry.Plan.Access.Hover);
            WriteVector(access, "dropLandingLocal", entry.Plan.Access.DropLandingLocal);
            WriteVector(access, "ladderMountLocal", entry.Plan.Access.LadderMountLocal);
            WriteVector(access, "ladderTopLocal", entry.Plan.Access.LadderTopLocal);
            access.SetInt("ladderIndex", entry.Plan.Access.LadderIndex);
            WriteFloat(access, "dropHeight", entry.Plan.Access.DropHeight);
            WriteFloat(access, "footToDeck", entry.Plan.Access.FootToDeck);
            WriteFloat(access, "altitude", entry.Plan.Access.Altitude);
            WriteVector(plan, "exit", entry.Plan.Exit);
            WriteVectors(plan, "egress", entry.Plan.Egress);
            plan.SetBool("corridorClear", entry.Plan.CorridorClear);
            WriteFloat(json, "routeMetres", entry.RouteMetres);
            WriteFloat(json, "lipNavGap", entry.LipNavGap);
            json.SetInt("searchSlices", entry.SearchSlices);
            WriteFloat(json, "searchWorkSeconds", entry.SearchWorkSeconds);
        }

        private static BlacksiteLandingCacheEntry ReadEntry(Y4NGZJsonObject json)
        {
            int mode = ReadInt(json, "mode");
            if (mode < (int)BlacksiteLandingSealMode.Ground || mode > (int)BlacksiteLandingSealMode.HoverObstructed)
                throw new FormatException("invalid landing seal mode");
            var candidate = RequireObject(json.GetValue("candidate"));
            var plan = RequireObject(json.GetValue("plan"));
            var rotation = RequireObject(plan.GetValue("rotation"));
            var access = RequireObject(plan.GetValue("access"));
            var landingAccess = new BlacksiteLandingAccess
            {
                GroundRoute = ReadVectors(access, "groundRoute"),
                Hover = ReadBool(access, "hover"),
                DropLandingLocal = ReadVector(access.GetValue("dropLandingLocal")),
                LadderMountLocal = ReadVector(access.GetValue("ladderMountLocal")),
                LadderTopLocal = ReadVector(access.GetValue("ladderTopLocal")),
                LadderIndex = ReadInt(access, "ladderIndex"),
                DropHeight = ReadFloat(access, "dropHeight"),
                FootToDeck = ReadFloat(access, "footToDeck"),
                Altitude = ReadFloat(access, "altitude"),
            };
            return new BlacksiteLandingCacheEntry
            {
                Key = ReadKey(json),
                Candidate = new BlacksiteLandingCandidate
                {
                    Mode = (BlacksiteLandingSealMode)mode,
                    Site = ReadVector(candidate.GetValue("site")),
                    Heading = ReadInt(candidate, "heading"),
                    PoseHeight = ReadInt(candidate, "poseHeight"),
                    Entrance = ReadVector(candidate.GetValue("entrance")),
                    Proofs = ReadStrings(json, "proofs"),
                },
                Plan = new BlacksiteLandingPlan(ReadVector(plan.GetValue("origin")),
                    new Quaternion(ReadFloat(rotation, "x"), ReadFloat(rotation, "y"),
                        ReadFloat(rotation, "z"), ReadFloat(rotation, "w")),
                    landingAccess, ReadVector(plan.GetValue("exit")), ReadVectors(plan, "egress"),
                    ReadBool(plan, "corridorClear")),
                RouteMetres = ReadFloat(json, "routeMetres"),
                LipNavGap = ReadFloat(json, "lipNavGap"),
                SearchSlices = ReadInt(json, "searchSlices"),
                SearchWorkSeconds = ReadFloat(json, "searchWorkSeconds"),
            };
        }

        private static BlacksiteLandingCacheKey ReadKey(Y4NGZJsonObject json)
        {
            string text = ReadString(json, "key"), scene = ReadString(json, "sceneName");
            int level = ReadInt(json, "levelId"), members = ReadInt(json, "members");
            string prefix = scene + "|" + level.ToString(CultureInfo.InvariantCulture)
                + "|m" + members.ToString(CultureInfo.InvariantCulture) + "|ship=";
            if (!text.StartsWith(prefix, StringComparison.Ordinal)) throw new FormatException("invalid landing key");
            int datum = text.IndexOf("|ftd=", prefix.Length, StringComparison.Ordinal);
            if (datum < 0) throw new FormatException("missing landing datum bucket");
            string[] ship = text.Substring(prefix.Length, datum - prefix.Length).Split(',');
            if (ship.Length != 3) throw new FormatException("invalid crew-ship buckets");
            var key = new BlacksiteLandingCacheKey(scene, level, members,
                new Vector3(ReadBucket(ship[0]), ReadBucket(ship[1]), ReadBucket(ship[2])),
                ReadBucket(text.Substring(datum + 5)));
            if (!string.Equals(text, key.Text, StringComparison.Ordinal)) throw new FormatException("noncanonical landing key");
            return key;
        }

        private static float ReadBucket(string value) => value == "nan" ? float.NaN
            : int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture) * .25f;

        private static Y4NGZJsonObject RequireObject(Y4NGZJsonValue value) => value as Y4NGZJsonObject
            ?? throw new FormatException("expected landing cache object");
        private static Y4NGZJsonArray RequireArray(Y4NGZJsonValue value) => value as Y4NGZJsonArray
            ?? throw new FormatException("expected landing cache array");
        private static string ReadString(Y4NGZJsonObject json, string name) => json.GetValue(name) is Y4NGZJsonString value
            ? value.Value : throw new FormatException("expected landing cache string: " + name);
        private static bool ReadBool(Y4NGZJsonObject json, string name) => json.GetValue(name) is Y4NGZJsonBool value
            ? value.Value : throw new FormatException("expected landing cache boolean: " + name);

        private static int ReadInt(Y4NGZJsonObject json, string name)
        {
            if (json.GetValue(name) is Y4NGZJsonNumber value
                && int.TryParse(value.Raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) return parsed;
            throw new FormatException("expected landing cache integer: " + name);
        }

        private static void WriteFloat(Y4NGZJsonObject json, string name, float value)
        {
            int bits = BitConverter.SingleToInt32Bits(value);
            // #1788: hover lipNavGap is NaN; preserve its bits and Mono's otherwise lossy negative zero.
            if (float.IsNaN(value) || float.IsInfinity(value) || bits == int.MinValue)
                json.SetString(name, "bits:" + bits.ToString("x8", CultureInfo.InvariantCulture));
            else json.SetFloat(name, value); // Y4NGZJson uses invariant round-trip (R) text.
        }

        private static float ReadFloat(Y4NGZJsonObject json, string name)
        {
            var value = json.GetValue(name);
            if (value is Y4NGZJsonNumber number
                && float.TryParse(number.Raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                && !float.IsNaN(parsed) && !float.IsInfinity(parsed)) return parsed;
            if (value is Y4NGZJsonString text && text.Value.Length == 13
                && text.Value.StartsWith("bits:", StringComparison.Ordinal)
                && int.TryParse(text.Value.Substring(5), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int bits))
                return BitConverter.Int32BitsToSingle(bits);
            throw new FormatException("expected landing cache float: " + name);
        }

        private static void WriteVector(Y4NGZJsonObject json, string name, Vector3 value)
        {
            var vector = json.SetObject(name);
            WriteVector(vector, value);
        }

        private static void WriteVector(Y4NGZJsonObject json, Vector3 value)
        {
            WriteFloat(json, "x", value.x);
            WriteFloat(json, "y", value.y);
            WriteFloat(json, "z", value.z);
        }

        private static Vector3 ReadVector(Y4NGZJsonValue value)
        {
            var vector = RequireObject(value);
            return new Vector3(ReadFloat(vector, "x"), ReadFloat(vector, "y"), ReadFloat(vector, "z"));
        }

        private static void WriteVectors(Y4NGZJsonObject json, string name, Vector3[] values)
        {
            if (values == null) { json.Set(name, Y4NGZJsonNull.Instance); return; }
            var array = json.SetArray(name);
            for (int i = 0; i < values.Length; i++) WriteVector(array.AddObject(), values[i]);
        }

        private static Vector3[] ReadVectors(Y4NGZJsonObject json, string name)
        {
            var value = json.GetValue(name);
            if (value is Y4NGZJsonNull) return null;
            var array = RequireArray(value);
            var vectors = new Vector3[array.Count];
            for (int i = 0; i < vectors.Length; i++) vectors[i] = ReadVector(array.Items[i]);
            return vectors;
        }

        private static void WriteStrings(Y4NGZJsonObject json, string name, string[] values)
        {
            if (values == null) { json.Set(name, Y4NGZJsonNull.Instance); return; }
            var array = json.SetArray(name);
            for (int i = 0; i < values.Length; i++)
                array.Add(values[i] == null ? (Y4NGZJsonValue)Y4NGZJsonNull.Instance : new Y4NGZJsonString(values[i]));
        }

        private static string[] ReadStrings(Y4NGZJsonObject json, string name)
        {
            var value = json.GetValue(name);
            if (value is Y4NGZJsonNull) return null;
            var array = RequireArray(value);
            var strings = new string[array.Count];
            for (int i = 0; i < strings.Length; i++)
                strings[i] = array.Items[i] is Y4NGZJsonNull ? null : array.Items[i] is Y4NGZJsonString text
                    ? text.Value : throw new FormatException("expected landing cache proof name");
            return strings;
        }
    }
}
