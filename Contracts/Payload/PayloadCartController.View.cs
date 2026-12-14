using GameNetcodeStuff;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZCore.Bindings;

namespace Y4NGZCompany.Contracts.Payload
{
    public partial class PayloadCartController
    {
        private TextMeshProUGUI[] _viewTipLines;
        private string[] _savedViewTips;
        private string _viewTipText;
        private string _viewTipToken;
        private string _sprintTipToken;
        private bool _viewTipApplied;
        private GrabbableObject _viewTipItem;
        private bool _viewTipPlayerDead;

        internal bool IsThirdPersonView => _thirdPersonView.IsApplied;

        private bool CanContinueLocalPush(PlayerControllerB player)
        {
            StartOfRound round = StartOfRound.Instance;
            return _localPushActive && player != null && player == _localPushPlayer
                && !player.isPlayerDead && player.isPlayerControlled && IsAttachedToLocalPlayer
                && (round == null || (!round.shipIsLeaving && !round.newGameIsLoading));
        }

        internal void ToggleLocalView()
        {
            // The third-person camera waits for the same settle as the arms (ApplyLocalPushLate).
            if (!CanContinueLocalPush(LocalPlayer()) || _pushSettleLateUpdates > 0)
                return;

            if (_thirdPersonView.IsApplied)
            {
                _thirdPersonView.Disable();
                RestoreGrabDistance(_localPushPlayer);
            }
            else
            {
                SaveAndExtendGrabDistance(_localPushPlayer);
                _thirdPersonView.Enable(_localPushPlayer);
            }
            RefreshViewControlTip();
        }

        // The base game's Switch item mode action, which the cart's view switch takes over while pushing.
        private static InputAction s_viewToggleAction;
        private static string ViewToggleToken => BindingLabel.Token(s_viewToggleAction ??= BindingLabel.Vanilla("ItemSecondaryUse"));

        // Optional reflection seam into Y4NGZUI.Y4ngzPromptOverlay so the third-person toggle prompt
        // stays visible on the themed HUD rail even when empty hands hide raw HUDManager.controlTipLines.
        private const string ViewPromptOverlayKey = "payload_view_toggle";
        private static bool s_promptOverlayResolved;
        private static System.Reflection.MethodInfo s_setPostPlayerMenuPrompt;
        private static System.Reflection.MethodInfo s_clearPostPlayerMenuPrompt;

        private static void EnsurePromptOverlayResolved()
        {
            if (s_promptOverlayResolved)
                return;
            s_promptOverlayResolved = true;
            try
            {
                System.Type t = System.Type.GetType("Y4NGZUI.Y4ngzPromptOverlay, Y4NGZUI", throwOnError: false);
                if (t == null)
                    return;
                const System.Reflection.BindingFlags flags =
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Static;
                s_setPostPlayerMenuPrompt = t.GetMethod("SetPostPlayerMenuPrompt", flags, null, new[] { typeof(string), typeof(string) }, null);
                s_clearPostPlayerMenuPrompt = t.GetMethod("ClearPostPlayerMenuPrompt", flags, null, new[] { typeof(string) }, null);
            }
            catch { }
        }

        private static void PublishViewPromptOverlay(string text)
        {
            EnsurePromptOverlayResolved();
            if (s_setPostPlayerMenuPrompt == null)
                return;
            try { s_setPostPlayerMenuPrompt.Invoke(null, new object[] { ViewPromptOverlayKey, text }); }
            catch { }
        }

        private static void ClearViewPromptOverlay()
        {
            EnsurePromptOverlayResolved();
            if (s_clearPostPlayerMenuPrompt == null)
                return;
            try { s_clearPostPlayerMenuPrompt.Invoke(null, new object[] { ViewPromptOverlayKey }); }
            catch { }
        }

        private void RefreshViewControlTip()
        {
            TextMeshProUGUI[] lines = HUDManager.Instance != null ? HUDManager.Instance.controlTipLines : null;
            if (!ReferenceEquals(lines, _viewTipLines))
            {
                RestoreViewControlTips();
                _viewTipLines = lines;
                if (lines != null)
                {
                    _savedViewTips = new string[lines.Length];
                    _viewTipItem = _localPushPlayer != null && _localPushPlayer.isHoldingObject
                        ? _localPushPlayer.currentlyHeldObjectServer : null;
                    _viewTipPlayerDead = _localPushPlayer != null && _localPushPlayer.isPlayerDead;
                    for (int i = 0; i < lines.Length; i++)
                        _savedViewTips[i] = lines[i] != null ? lines[i].text : string.Empty;
                }
            }
            if (lines == null || lines.Length == 0)
                return;
            DiscardStaleItemTips();

            // Preserve fresh item tips written while pushing as well as the original snapshot.
            // Write the vanilla source, not a second overlay. Under Y4NGZUI's Vanilla/Stock column,
            // stock lines stay in place and display as authored; Y4NGZUI-owned themed rows read them
            // only while raw control tips are visible.
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i] != null && _viewTipText != null
                    && lines[i].text != (i == 0 ? _viewTipText : string.Empty))
                    _savedViewTips[i] = lines[i].text;
            }
            bool applied = _thirdPersonView.IsApplied;
            string token = ViewToggleToken;
            string sprint = BindingLabel.Token(s_sprintAction ??= BindingLabel.Vanilla("Sprint"));
            if (_viewTipText == null || applied != _viewTipApplied || !ReferenceEquals(token, _viewTipToken)
                || !ReferenceEquals(sprint, _sprintTipToken))
            {
                _viewTipApplied = applied;
                _viewTipToken = token;
                _sprintTipToken = sprint;
                _viewTipText = string.Concat(applied ? "First" : "Third", " person : ", token);
                if (!string.IsNullOrEmpty(sprint)) _viewTipText += "   Sprint : " + sprint;
            }
            for (int i = 0; i < lines.Length; i++)
            {
                string text = i == 0 ? _viewTipText : string.Empty;
                if (lines[i] != null && lines[i].text != text)
                    lines[i].text = text;
            }
            PublishViewPromptOverlay(_viewTipText);
        }

        private void DiscardStaleItemTips()
        {
            // Local drop clears isHoldingObject before the server acknowledges the object reference.
            GrabbableObject item = _localPushPlayer != null && _localPushPlayer.isHoldingObject
                ? _localPushPlayer.currentlyHeldObjectServer : null;
            bool dead = _localPushPlayer != null && _localPushPlayer.isPlayerDead;
            if (!ReferenceEquals(item, _viewTipItem) || dead != _viewTipPlayerDead)
            {
                // Clearing an already blank leased slot is not an observable text change.
                // Invalidate the old item's snapshot before collecting the new item's writes.
                if (_savedViewTips != null)
                    System.Array.Clear(_savedViewTips, 0, _savedViewTips.Length);
                _viewTipItem = item;
                _viewTipPlayerDead = dead;
            }
        }

        private void RestoreViewControlTips()
        {
            DiscardStaleItemTips();
            if (_viewTipLines != null && _savedViewTips != null)
            {
                for (int i = 0; i < _viewTipLines.Length; i++)
                {
                    if (_viewTipLines[i] != null && _viewTipLines[i].text == (i == 0 ? _viewTipText : string.Empty))
                        _viewTipLines[i].text = _savedViewTips[i] ?? string.Empty;
                }
            }
            _viewTipLines = null;
            _savedViewTips = null;
            _viewTipText = null;
            _viewTipItem = null;
            _viewTipPlayerDead = false;
            ClearViewPromptOverlay();
        }
    }
}
