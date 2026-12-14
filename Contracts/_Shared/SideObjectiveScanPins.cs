using System;
using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Experience.Scan;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The card sections' scan pins, one per side slot, owned by the ContractHUDManager. A section's
    /// live reveal pins a scan node on its subject through Core's <see cref="PinnedScanNodes"/> for
    /// <see cref="SideObjectiveScanPinPolicy.RevealSeconds"/>, whatever the range or line of sight; a live
    /// completion puts the completion row on our node and pins it for
    /// <see cref="SideObjectiveScanPinPolicy.CompletionSeconds"/>; the section leaving the card unpins it
    /// and destroys the node if we made it. The subject's own plain scan node is pinned when it has one
    /// (<see cref="SideObjectiveScanPinPolicy.CanReuse"/>); it keeps its text and is never destroyed here.
    /// Per peer and local: nothing is networked. Called on edges only, never per frame. Presentation only:
    /// a fault in a pin logs one warning (<see cref="ReportFault"/>) and never reaches the caller, whose
    /// reveal, cue or hide flow carries on.
    /// </summary>
    internal sealed class SideObjectiveScanPins
    {
        private const string NodeName = "Y4NGZSideObjectiveScanNode";
        private const float NodeRadius = .5f;

        private static readonly List<ScanNodeProperties> NodeScratch = new List<ScanNodeProperties>(4);
        private static readonly List<Renderer> RendererScratch = new List<Renderer>(32);
        private static bool _faultReported;

        private readonly ScanNodeProperties[] _nodes;
        private readonly bool[] _owned;

        internal SideObjectiveScanPins(int slotCount)
        {
            _nodes = new ScanNodeProperties[slotCount];
            _owned = new bool[slotCount];
        }

        /// <summary>
        /// Pins slot <paramref name="slot"/>'s subject: its own plain scan node when it has one, else a node
        /// of ours parented to it at <paramref name="worldPosition"/>. A destroyed subject pins nothing; a
        /// node of ours that Core refuses to pin is destroyed at once.
        /// </summary>
        internal void Reveal(int slot, Transform subject, Vector3 worldPosition, string header, string subText)
        {
            Release(slot);
            if (subject == null)
                return;

            try
            {
                ScanNodeProperties node = FindReusableNode(subject);
                bool owned = node == null;
                if (owned)
                    node = CreateNode(subject, worldPosition, header, subText);
                // Held before the pin, so a node of ours always leaves through Release, whatever follows.
                _nodes[slot] = node;
                _owned[slot] = owned;
                if (!PinnedScanNodes.Pin(node, SideObjectiveScanPinPolicy.RevealSeconds))
                    Release(slot);
            }
            catch (Exception e)
            {
                ReportFault(e);
            }
        }

        /// <summary>Slot <paramref name="slot"/>'s live completion: our node takes the completion row, and the
        /// node is pinned again. Nothing when the slot pinned nothing or its node is gone.</summary>
        internal void Complete(int slot, string subText)
        {
            try
            {
                ScanNodeProperties node = _nodes[slot];
                if (node == null)
                    return;
                if (_owned[slot])
                    node.subText = subText;
                PinnedScanNodes.Pin(node, SideObjectiveScanPinPolicy.CompletionSeconds);
            }
            catch (Exception e)
            {
                ReportFault(e);
            }
        }

        /// <summary>Unpins slot <paramref name="slot"/>'s node and destroys it if it is ours.</summary>
        internal void Release(int slot)
        {
            ScanNodeProperties node = _nodes[slot];
            bool owned = _owned[slot];
            _nodes[slot] = null;
            _owned[slot] = false;
            if (ReferenceEquals(node, null))
                return;

            try
            {
                // By reference, so a node destroyed with its subject still leaves the pin set.
                PinnedScanNodes.Unpin(node);
                if (owned && node != null)
                    DestroyOwned(node);
            }
            catch (Exception e)
            {
                ReportFault(e);
            }
        }

        /// <summary>Destroy runs at the end of the frame; deactivating first takes the node out of the scan
        /// and out of the subject's active hierarchy now, so a same-frame reveal never finds it reusable.</summary>
        private static void DestroyOwned(ScanNodeProperties node)
        {
            GameObject scanObject = node.gameObject;
            scanObject.SetActive(false);
            UnityEngine.Object.Destroy(scanObject);
        }

        internal void ReleaseAll()
        {
            for (int i = 0; i < _nodes.Length; i++)
                Release(i);
        }

        /// <summary>A pin fault, from here or from resolving a subject: one warning a session; the card
        /// carries on without the pin.</summary>
        internal static void ReportFault(Exception e)
        {
            if (_faultReported)
                return;
            _faultReported = true;
            ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Side] A side-objective scan pin failed; the card carries on without it: {e}");
        }

        /// <summary>
        /// The point a pin marks on <paramref name="subject"/>: the centre of its mesh renderers' bounds
        /// (renderers under a scan node left out, as ObjectiveGlintRuntime does), else its position.
        /// </summary>
        internal static Vector3 SubjectPoint(Transform subject)
        {
            RendererScratch.Clear();
            subject.GetComponentsInChildren(false, RendererScratch);
            bool found = false;
            Bounds bounds = default;
            for (int i = 0; i < RendererScratch.Count; i++)
            {
                Renderer renderer = RendererScratch[i];
                if (renderer == null || !renderer.enabled
                    || !(renderer is MeshRenderer || renderer is SkinnedMeshRenderer)
                    || renderer.GetComponentInParent<ScanNodeProperties>() != null)
                    continue;
                if (found)
                {
                    bounds.Encapsulate(renderer.bounds);
                }
                else
                {
                    bounds = renderer.bounds;
                    found = true;
                }
            }

            RendererScratch.Clear();
            return found ? bounds.center : subject.position;
        }

        private static ScanNodeProperties FindReusableNode(Transform subject)
        {
            ScanNodeProperties reusable = null;
            NodeScratch.Clear();
            subject.GetComponentsInChildren(false, NodeScratch);
            for (int i = 0; i < NodeScratch.Count; i++)
            {
                ScanNodeProperties node = NodeScratch[i];
                if (node == null)
                    continue;
                Collider collider = node.GetComponent<Collider>();
                bool scanCollider = collider != null && collider.enabled && node.gameObject.layer == ScanNodePolicy.Layer;
                if (SideObjectiveScanPinPolicy.CanReuse(node.gameObject.activeInHierarchy, scanCollider, node.creatureScanID, node.nodeType))
                {
                    reusable = node;
                    break;
                }
            }

            NodeScratch.Clear();
            return reusable;
        }

        /// <summary>A fixture scan node: the trigger collider and the
        /// ScanNodeProperties share one GameObject, which vanilla's scan reads off the hit collider. The pin
        /// ignores range and line of sight; once it runs out the node follows the fixture scan policy
        /// (20 m, line of sight) until the section leaves the card.</summary>
        private static ScanNodeProperties CreateNode(Transform subject, Vector3 worldPosition, string header, string subText)
        {
            var scanObject = new GameObject(NodeName);
            scanObject.transform.SetParent(subject, false);
            scanObject.transform.position = worldPosition;

            var collider = scanObject.AddComponent<SphereCollider>();
            collider.radius = NodeRadius;
            collider.isTrigger = true;

            var node = scanObject.AddComponent<ScanNodeProperties>();
            ScanNodePolicy.Apply(node, ScanNodeRole.Fixture, ScanNodePolicy.PointOfInterest, header, subText);
            node.scrapValue = 0;
            return node;
        }
    }
}
