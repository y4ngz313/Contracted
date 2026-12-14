using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy.AI;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// #1863 S2 (D5): the chainsaw finisher's kill-frame code, compiled before the first kill calls it.
    ///
    /// Pilot put a game process's first finisher gib at 58-82 ms against 17-32 ms for every later one,
    /// and <c>KillLocalVictim</c>'s own steps at 0.7-3.1 ms on the first kill against 0.01-0.05 ms
    /// after. A cost the second kill does not pay is a first use: the Mono JIT compiling each method on
    /// its first call, plus the gib's one lazy reflection lookup. This pays them on ordinary frames, the
    /// way <c>BlacksiteRuntimePrewarm</c> does for Blacksite: <c>MethodHandle.GetFunctionPointer</c>
    /// compiles a method without running it (<c>RuntimeHelpers.PrepareMethod</c> is a no-op on Mono),
    /// for at most <see cref="SliceMilliseconds"/> of main-thread time per frame and at least one unit.
    ///
    /// Once per process and local to each peer: the first <c>BundyAIBase.Start</c> on this peer starts
    /// it on Contracted's persistent host, from the next frame (a coroutine, because
    /// ModuleTickRegistry cannot unregister a finished tick). It reads and writes no gameplay or
    /// replicated state and no round resets it; a kill that lands before it completes runs exactly as
    /// before and only pays for what is not compiled yet.
    /// </summary>
    internal static class BundyFinisherCodeWarm
    {
        // Compile/MethodsOf/Compilable mirror BlacksiteRuntimePrewarm.cs; extracting one shared helper is a follow-up on #1863.
        private const double SliceMilliseconds = 1.5;
        private const BindingFlags DeclaredMethods = BindingFlags.Instance | BindingFlags.Static
            | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        // Instance only: static constructors are not compiled directly, but Mono may run a type's class
        // initializer when it compiles one of its methods. The walked types' static initializers were
        // audited for #1863 and only build collections, constants or shader IDs, so a new walked type
        // must keep its static initializers free of config, round or asset access.
        private const BindingFlags InstanceConstructors = BindingFlags.Instance
            | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly long SliceTicks = (long)(SliceMilliseconds * Stopwatch.Frequency / 1000.0);

        private enum Stage : byte
        {
            GibLookup,
            Compile,
            RegistryGenerics,
            StopReason,
            Done,
        }

        private static Stage _stage;
        private static bool _running;
        private static Queue<Type> _types;
        private static HashSet<Type> _queued;
        // The type whose methods are being compiled; its nested types are queued after them.
        private static Type _expanding;
        private static MethodBase[] _methods = Array.Empty<MethodBase>();
        private static int _methodIndex;
        private static int _compiled, _typeCount, _failed, _frames;
        private static long _ticks;

        /// <summary>Starts the warm unless it is running or done. Nothing runs on the calling frame.</summary>
        internal static void Begin()
        {
            if (_running || _stage == Stage.Done)
                return;

            MonoBehaviour host = Plugin.CoroutineHost;
            if (host == null || !host.isActiveAndEnabled)
                return;

            _running = true;
            try
            {
                host.StartCoroutine(Run());
            }
            catch (Exception e)
            {
                _running = false;
                BundyPlugin.Log?.LogWarning($"[Bundy] Finisher code warm could not start: {e.GetType().Name}: {e.Message}");
            }
        }

        private static IEnumerator Run()
        {
            while (_stage != Stage.Done)
            {
                yield return null;
                long start = Stopwatch.GetTimestamp();
                long deadline = start + SliceTicks;
                do
                    RunUnit();
                while (_stage != Stage.Done && Stopwatch.GetTimestamp() < deadline);
                _ticks += Stopwatch.GetTimestamp() - start;
                _frames++;
            }

            _running = false;
            if (BundyPlugin.Log != null)
            {
                string milliseconds = (_ticks * 1000d / Stopwatch.Frequency).ToString("0.00", CultureInfo.InvariantCulture);
                BundyPlugin.Log.LogInfo(
                    $"[Bundy] [BundyFinisherPlaytest] gib code warm: compiled {_compiled} method(s) of {_typeCount} type(s), " +
                    $"{_failed} failed, {milliseconds} ms over {_frames} frame(s).");
            }
        }

        // The two warms the kill pays most for go first; the stop-reason parse goes last, since it
        // needs the Interactions types, which can resolve after the first Bundy spawns.
        private static void RunUnit()
        {
            switch (_stage)
            {
                case Stage.GibLookup:
                    Warm(BundyBloodFXBridge.PrepareFinisherGib);
                    _stage = Stage.Compile;
                    break;
                case Stage.Compile:
                    if (!CompileNext())
                        _stage = Stage.RegistryGenerics;
                    break;
                case Stage.RegistryGenerics:
                    Warm(BundyFinisherCollisionSuppressor.WarmRegistryGenerics);
                    _stage = Stage.StopReason;
                    break;
                default:
                    Warm(ParseStopReason);
                    _stage = Stage.Done;
                    break;
            }
        }

        private static void Warm(Action warm)
        {
            try
            {
                warm();
            }
            catch (Exception)
            {
                _failed++;
            }
        }

        // The kill stops its Interactions session as Requested (TryStopApiHandle). Enum.Parse builds
        // the enum's name table on its first call per type; nothing in the Interactions API is called.
        private static void ParseStopReason()
        {
            Type stopReason = BundyVictimInteractionsBridge.ResolvedStopReasonType;
            if (stopReason != null)
                Enum.Parse(stopReason, "Requested");
        }

        /// <summary>
        /// One unit: the next method's compile, the type list, the next type's method list, or a finished
        /// type's nested types. False once every type is done. The lists are separate units because a cold
        /// BundyAIBase (over a thousand methods, 31 nested types) costs a few ms to reflect over at once.
        /// </summary>
        private static bool CompileNext()
        {
            if (_methodIndex < _methods.Length)
            {
                Compile(_methods[_methodIndex++]);
                return true;
            }

            if (_types == null)
            {
                _types = QueueTypes();
                return true;
            }

            if (_expanding != null)
            {
                EnqueueNested(_expanding);
                _expanding = null;
                return true;
            }

            if (_types.Count == 0)
            {
                _methods = Array.Empty<MethodBase>();
                _queued = null;
                return false;
            }

            _expanding = _types.Dequeue();
            _methods = MethodsOf(_expanding);
            _methodIndex = 0;
            _typeCount++;
            return true;
        }

        private static void Compile(MethodBase method)
        {
            try
            {
                method.MethodHandle.GetFunctionPointer();
                _compiled++;
            }
            catch (Exception)
            {
                _failed++;
            }
        }

        private static MethodBase[] MethodsOf(Type type)
        {
            try
            {
                MethodInfo[] methods = type.GetMethods(DeclaredMethods);
                ConstructorInfo[] constructors = type.GetConstructors(InstanceConstructors);
                bool bridge = IsBloodFXBridge(type);
                var compilable = new List<MethodBase>(methods.Length + constructors.Length);
                for (int i = 0; i < methods.Length; i++)
                {
                    if (Compilable(methods[i]) && (!bridge || BundyBloodFXBridge.CompilesAhead(methods[i])))
                        compilable.Add(methods[i]);
                }

                for (int i = 0; i < constructors.Length; i++)
                {
                    if (Compilable(constructors[i]) && (!bridge || BundyBloodFXBridge.CompilesAhead(constructors[i])))
                        compilable.Add(constructors[i]);
                }

                return compilable.ToArray();
            }
            catch (Exception)
            {
                _failed++;
                return Array.Empty<MethodBase>();
            }
        }

        // The bridge's methods, and any compiler-generated code nested in it, name BloodFX types.
        private static bool IsBloodFXBridge(Type type)
        {
            for (Type current = type; current != null; current = current.DeclaringType)
            {
                if (current == typeof(BundyBloodFXBridge))
                    return true;
            }

            return false;
        }

        private static bool Compilable(MethodBase method)
        {
            if (method.IsAbstract || method.ContainsGenericParameters)
                return false;
            if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0)
                return false;
            MethodImplAttributes impl = method.MethodImplementationFlags;
            return (impl & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) == 0;
        }

        /// <summary>
        /// The kill frame's owners in call order; each type's nested types (lambdas, closures, iterators,
        /// the Interactions victim lock) are queued once its own methods are compiled. BundyAIChainsaw is
        /// the one concrete Bundy.
        /// </summary>
        private static Queue<Type> QueueTypes()
        {
            var types = new Queue<Type>();
            _queued = new HashSet<Type>();
            Enqueue(types, typeof(BundyAIBase));
            Enqueue(types, typeof(BundyAIChainsaw));
            Enqueue(types, typeof(BundyVictimInteractionsBridge));
            Enqueue(types, typeof(BundyFinisherDeathPose));
            Enqueue(types, typeof(BundyFinisherCollisionSuppressor));
            Enqueue(types, typeof(BundyBloodFXBridge));
            Enqueue(types, typeof(BundyFinisherClock));
            Enqueue(types, typeof(BundyFinisherLaunch));
            Enqueue(types, typeof(BundyFinisherGibKind));
            Enqueue(types, typeof(BundyFinisherClearancePolicy));
            // What OnFinisherImpact and KillLocalVictim reach besides the above: the generation gate
            // and snapshot, the server-clock timeline and kill time, the owner's kill cue, the legacy
            // blood fallback, and the SpawnDeadBody postfix that poses the corpse.
            Enqueue(types, typeof(BundyFinisherGenerationGate));
            Enqueue(types, typeof(BundyFinisherSnapshot));
            Enqueue(types, typeof(BundyFinisherTimeline));
            Enqueue(types, typeof(BundyFinisherKillTime));
            Enqueue(types, typeof(BundyFinisherKillCueGate));
            Enqueue(types, typeof(BundyFinisherOneShotPlayback));
            Enqueue(types, typeof(BundyFinisherBloodVfx));
            Enqueue(types, typeof(BundyFinisherRoundLifecyclePatches));
            Enqueue(types, typeof(BundyFinisherDeathPosePolicy));
            return types;
        }

        private static void Enqueue(Queue<Type> types, Type type)
        {
            if (type == null || type.IsInterface || type.IsEnum || type.ContainsGenericParameters || !_queued.Add(type))
                return;

            types.Enqueue(type);
        }

        private static void EnqueueNested(Type type)
        {
            try
            {
                foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    Enqueue(_types, nested);
            }
            catch (Exception)
            {
                _failed++;
            }
        }
    }
}
