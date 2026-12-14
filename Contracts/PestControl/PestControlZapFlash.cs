using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// #1878 D19. The electrocution strobe on one zapped creature: every visible mesh and skinned
    /// renderer swaps all of its material slots to the kit's white material, then its black one, at
    /// <see cref="PestControlZapTimeline.ElectrocuteFlashHz"/>, and gets its own material array back
    /// on <see cref="Restore"/>.
    ///
    /// <see cref="Begin"/> captures each renderer's <c>sharedMaterials</c> once (the strobe's only
    /// allocation); <see cref="Apply"/> assigns only when the colour changes and reuses one cached
    /// array per slot count, so a frame of the strobe allocates nothing. The restore writes the
    /// captured arrays back, so a material another system swapped in mid-zap is overwritten.
    /// </summary>
    internal sealed class PestControlZapFlash
    {
        private static readonly Dictionary<int, Material[]> WhiteSets = new Dictionary<int, Material[]>(4);
        private static readonly Dictionary<int, Material[]> BlackSets = new Dictionary<int, Material[]>(4);

        private readonly List<Renderer> _renderers = new List<Renderer>(8);
        private readonly List<Material[]> _originals = new List<Material[]>(8);
        private Material _white;
        private Material _black;
        private int _shown = -1;

        /// <summary>Renderers the strobe holds; zero when nothing is captured.</summary>
        internal int RendererCount => _renderers.Count;

        /// <summary>
        /// Restores any previous capture, then captures every enabled, active
        /// <see cref="MeshRenderer"/> and <see cref="SkinnedMeshRenderer"/> under
        /// <paramref name="body"/>, skipping <paramref name="skipLayer"/> (the radar dot).
        /// <paramref name="scratch"/> is a caller-owned list, cleared on return.
        /// </summary>
        internal void Begin(Transform body, Material white, Material black, List<Renderer> scratch, int skipLayer)
        {
            Restore();
            if (body == null || white == null || black == null)
                return;

            _white = white;
            _black = black;
            scratch.Clear();
            body.GetComponentsInChildren(true, scratch);
            for (int i = 0; i < scratch.Count; i++)
            {
                Renderer renderer = scratch[i];
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                    continue;
                if (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer))
                    continue;
                if (skipLayer >= 0 && renderer.gameObject.layer == skipLayer)
                    continue;

                Material[] original = renderer.sharedMaterials;
                if (original == null || original.Length == 0)
                    continue;

                _renderers.Add(renderer);
                _originals.Add(original);
            }

            scratch.Clear();
        }

        /// <summary>Shows white or black on every captured renderer; a no-op when that colour already shows.</summary>
        internal void Apply(bool white)
        {
            int shown = white ? 0 : 1;
            if (shown == _shown || _renderers.Count == 0)
                return;

            _shown = shown;
            Material material = white ? _white : _black;
            Dictionary<int, Material[]> sets = white ? WhiteSets : BlackSets;
            for (int i = 0; i < _renderers.Count; i++)
            {
                Renderer renderer = _renderers[i];
                if (renderer != null)
                    renderer.sharedMaterials = SetOf(sets, material, _originals[i].Length);
            }
        }

        /// <summary>Gives every captured renderer that still exists its own materials back, and forgets the capture.</summary>
        internal void Restore()
        {
            for (int i = 0; i < _renderers.Count; i++)
            {
                Renderer renderer = _renderers[i];
                if (renderer != null)
                    renderer.sharedMaterials = _originals[i];
            }

            _renderers.Clear();
            _originals.Clear();
            _white = null;
            _black = null;
            _shown = -1;
        }

        /// <summary>One array of <paramref name="count"/> copies of <paramref name="material"/>, built once per slot count.</summary>
        private static Material[] SetOf(Dictionary<int, Material[]> sets, Material material, int count)
        {
            if (sets.TryGetValue(count, out Material[] set) && set[0] == material)
                return set;

            set = new Material[count];
            for (int i = 0; i < count; i++)
                set[i] = material;
            sets[count] = set;
            return set;
        }
    }
}
