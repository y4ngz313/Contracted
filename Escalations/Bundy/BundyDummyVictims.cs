using GameNetcodeStuff;
using Unity.Netcode;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// #1396 D3: live adapter for <see cref="BundyDummyVictimPolicy"/>. Reads the vanilla and Netcode
/// fields a Y4NGZDebugTools dummy player is recognised by and hands them to the pure rule. Both
/// members run on per-frame server paths, so they allocate nothing and fail fast on the plain
/// field reads before touching the singletons.
/// </summary>
internal static class BundyDummyVictims
{
    /// <summary>
    /// True for a living host-owned dummy slot. "Living" is the Stranger's candidate rule and
    /// Bundy's own <c>IsLivingPlayer</c>: controlled, alive and active in the hierarchy, so every
    /// dummy reported here is also a Stranger candidate. A missing singleton means not a dummy, and
    /// so does every client: only the server can own a dummy slot.
    /// </summary>
    internal static bool IsLivingHostDummy(PlayerControllerB player)
    {
        if (player == null || !player.isPlayerControlled || player.isPlayerDead)
            return false;

        NetworkManager network = NetworkManager.Singleton;
        GameNetworkManager gameNetwork = GameNetworkManager.Instance;
        StartOfRound round = StartOfRound.Instance;
        if (network == null || gameNetwork == null || round == null || round.ClientPlayerList == null)
            return false;

        bool listedToThisSlot =
            round.ClientPlayerList.TryGetValue(player.actualClientId, out int listedSlot) &&
            listedSlot == (int)player.playerClientId;
        return BundyDummyVictimPolicy.IsHostDummy(
                network.IsServer,
                player.IsOwner,
                player.isPlayerControlled,
                player.isPlayerDead,
                gameNetwork.localPlayerController == player,
                listedToThisSlot) &&
            player.gameObject.activeInHierarchy;
    }

    internal static bool AnyLivingHostDummy(PlayerControllerB[] players)
    {
        if (players == null)
            return false;

        for (int i = 0; i < players.Length; i++)
        {
            if (IsLivingHostDummy(players[i]))
                return true;
        }

        return false;
    }
}
