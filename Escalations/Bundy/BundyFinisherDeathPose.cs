using System;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// #1746 SP7 (Q1a): the Unity side of <see cref="BundyFinisherDeathPosePolicy"/>. The finisher kill
/// (KillLocalVictim, on every peer) captures the victim's clip-posed body parts before its
/// presentation stop restores the standing pose. The SpawnDeadBody postfix in
/// <see cref="BundyFinisherRoundLifecyclePatches"/> moves the new corpse's parts onto them and sets
/// overrideSpawnPosition, so DeadBodyInfo.Start (DeadBodyInfo.cs:172-177) skips its copy of the
/// restored pose. Each peer captures and spends its own pose; nothing crosses the network. One slot:
/// a new capture replaces the previous one.
/// </summary>
internal static class BundyFinisherDeathPose
{
    private static Vector3[] _positions = Array.Empty<Vector3>();
    private static bool[] _captured = Array.Empty<bool>();
    private static int _count;
    private static bool _hasStash;
    private static int _player = -1;
    private static double _time;
    private static bool _consumed;

    /// <summary>The world positions of <paramref name="victim"/>'s body parts now, for its corpse.</summary>
    internal static void Capture(PlayerControllerB victim, int playerIndex)
    {
        Transform[] parts = victim != null ? victim.bodyParts : null;
        if (parts == null || !HasAnyPart(parts))
            return;

        if (_positions.Length < parts.Length)
        {
            _positions = new Vector3[parts.Length];
            _captured = new bool[parts.Length];
        }

        for (int i = 0; i < parts.Length; i++)
        {
            Transform part = parts[i];
            _captured[i] = part != null;
            _positions[i] = part != null ? part.position : Vector3.zero;
        }

        _count = parts.Length;
        _hasStash = true;
        _player = playerIndex;
        _time = Time.timeAsDouble;
        _consumed = false;
    }

    /// <summary>
    /// <paramref name="player"/> has just spawned its corpse (deadBody) for <paramref name="playerId"/>:
    /// start it in that player's captured kill pose when the policy says so. One Info line per corpse.
    /// </summary>
    internal static void TryApply(PlayerControllerB player, int playerId)
    {
        DeadBodyInfo body = player != null ? player.deadBody : null;
        if (body == null || body.playerObjectId != playerId)
            return;

        // No Bundy finisher stash: an ordinary corpse, nothing to apply and nothing to log.
        if (!_hasStash)
            return;

        Rigidbody[] corpseParts = body.bodyParts;
        int count = corpseParts != null ? Math.Min(_count, corpseParts.Length) : 0;
        Transform root = player.thisPlayerBody;
        float maxPartDistance = root != null ? MaxCapturedDistance(root.position, count) : float.PositiveInfinity;
        double now = Time.timeAsDouble;
        BundyFinisherDeathPoseResult result = BundyFinisherDeathPosePolicy.Decide(
            _hasStash, _player, _time, _consumed, playerId, now, maxPartDistance);

        int written = 0;
        float maxOffset = 0f;
        if (result == BundyFinisherDeathPoseResult.Apply)
        {
            Transform[] live = player.bodyParts;
            for (int i = 0; i < count; i++)
            {
                Rigidbody part = corpseParts[i];
                if (part == null || !_captured[i])
                    continue;

                // A Rigidbody write, as vanilla's own copy in DeadBodyInfo.Start.
                part.position = _positions[i];
                written++;
                // How far this part starts from the restored live pose vanilla would have copied.
                if (live != null && i < live.Length && live[i] != null)
                    maxOffset = Mathf.Max(maxOffset, Vector3.Distance(_positions[i], live[i].position));
            }

            if (written > 0)
                body.overrideSpawnPosition = true;
            _consumed = true;
        }

        if (BundyPlugin.Log == null)
            return;

        BundyPlugin.Log.LogInfo(
            $"[Bundy] Finisher corpse pose for {PlayerLabel(player)}: playerId={playerId}, result={result}, " +
            $"age={now - _time:F3}s, stashPlayer={_player}, partsWritten={written}/{count}, " +
            $"maxOffset={maxOffset:F2}m, maxPartDistance={maxPartDistance:F2}m.");
    }

    /// <summary>Round boundaries: a pose never outlives its round.</summary>
    internal static void ClearAll()
    {
        _hasStash = false;
        _player = -1;
        _time = 0;
        _consumed = false;
        _count = 0;
    }

    private static bool HasAnyPart(Transform[] parts)
    {
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] != null)
                return true;
        }

        return false;
    }

    private static float MaxCapturedDistance(Vector3 root, int count)
    {
        float max = 0f;
        for (int i = 0; i < count; i++)
        {
            if (_captured[i])
                max = Mathf.Max(max, Vector3.Distance(_positions[i], root));
        }

        return max;
    }

    private static string PlayerLabel(PlayerControllerB player)
    {
        return $"{player.playerUsername} (clientId={player.actualClientId})";
    }
}
