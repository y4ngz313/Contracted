using System;
using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZCore.Bindings;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Keeps a hover tip or grab tooltip of the form <c>Verb : [key]</c> (<c>Verb : Hold [key]</c>) naming the key bound
    /// to the base game's Interact action, and rewrites it after a rebind or a device switch. The text is composed only
    /// when the binding label changes, so a steady frame allocates nothing. A hover tip another writer replaced in the
    /// meantime, such as a bracketed status, is left alone. Local only.
    /// </summary>
    internal sealed class InteractPrompt : MonoBehaviour
    {
        private static InputAction s_interact;

        // Serialized so a clone of a prefab that carries the component keeps its wording.
        [SerializeField] private string _verb;
        [SerializeField] private bool _hold;
        private InteractTrigger _trigger;
        private GrabbableObject _grab;
        private string _token;
        private string _text;

        /// <summary>The base game's Interact action, cached; null while the input asset is missing.</summary>
        internal static InputAction Action => s_interact ??= BindingLabel.Vanilla("Interact");

        internal static void Set(InteractTrigger trigger, string verb, bool hold = false)
        {
            InteractPrompt prompt = For(trigger.gameObject);
            prompt._trigger = trigger;
            trigger.hoverTip = prompt.Compose(verb, hold);
        }

        internal static void Set(GrabbableObject grab, string verb)
        {
            InteractPrompt prompt = For(grab.gameObject);
            prompt._grab = grab;
            grab.customGrabTooltip = prompt.Compose(verb, false);
        }

        private static InteractPrompt For(GameObject target)
            => target.TryGetComponent(out InteractPrompt prompt) ? prompt : target.AddComponent<InteractPrompt>();

        private string Compose(string verb, bool hold)
        {
            string token = BindingLabel.Token(Action);
            if (_text == null || _verb != verb || _hold != hold || !ReferenceEquals(_token, token))
            {
                _verb = verb;
                _hold = hold;
                _token = token;
                _text = string.Concat(verb, hold ? " : Hold " : " : ", token);
            }
            return _text;
        }

        private void Awake()
        {
            _trigger ??= GetComponent<InteractTrigger>();
            _grab ??= GetComponent<GrabbableObject>();
        }

        private void Update()
        {
            if (ReferenceEquals(_token, BindingLabel.Token(Action)))
                return;

            string previous = _text;
            string text = Compose(_verb, _hold);
            // NEW-10: use value equality (cloned prefabs deserialize distinct string instances) and
            // guard customGrabTooltip against clobbering dynamic tooltips we do not own.
            if (_trigger != null && string.Equals(_trigger.hoverTip, previous, StringComparison.Ordinal))
                _trigger.hoverTip = text;
            else if (_grab != null && string.Equals(_grab.customGrabTooltip, previous, StringComparison.Ordinal))
                _grab.customGrabTooltip = text;
        }
    }
}
