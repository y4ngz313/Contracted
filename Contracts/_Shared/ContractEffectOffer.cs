using System;
using System.Collections.Generic;
using Y4NGZCompany.Core;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The weighted packages of one tier list. A package is a whole effect plan; a pick takes one package,
    /// each in proportion to its weight against the others. A list written without packages is one package.
    /// </summary>
    internal sealed class ContractEffectOffer
    {
        internal const int DefaultWeight = 100;
        internal const int MaxWeight = 1000;
        internal const int MaxPackages = 16;

        private readonly ContractEffectPlan[] _plans;
        private readonly WeightedLootEntry[] _weights;

        /// <summary>One package per plan, weighted by the weight at the same index (1 to <see cref="MaxWeight"/>).</summary>
        internal ContractEffectOffer(IReadOnlyList<ContractEffectPlan> plans, IReadOnlyList<int> weights)
        {
            if (plans == null || weights == null || plans.Count == 0 || plans.Count != weights.Count)
                throw new ArgumentException("An offer needs at least one package and one weight per package.");

            _plans = new ContractEffectPlan[plans.Count];
            _weights = new WeightedLootEntry[plans.Count];
            for (int i = 0; i < plans.Count; i++)
            {
                if (weights[i] < 1 || weights[i] > MaxWeight)
                    throw new ArgumentOutOfRangeException(nameof(weights));
                _plans[i] = plans[i] ?? throw new ArgumentNullException(nameof(plans));
                _weights[i] = new WeightedLootEntry(string.Empty, weights[i], 1);
            }
        }

        internal int Count => _plans.Length;

        internal static ContractEffectOffer Single(ContractEffectPlan plan) =>
            new ContractEffectOffer(new[] { plan }, new[] { DefaultWeight });

        internal ContractEffectPlan Plan(int index) => _plans[index];

        internal int Weight(int index) => _weights[index].Weight;

        /// <summary>The package <paramref name="seed"/> picks; a single package is returned without a draw.</summary>
        internal ContractEffectPlan Pick(int seed) =>
            _plans.Length == 1 ? _plans[0] : _plans[WeightedLootPool.PickIndex(_weights, Unit(seed))];

        /// <summary>The SplitMix64 finalizer of <paramref name="seed"/>, its top 53 bits as a value in [0, 1).</summary>
        internal static double Unit(int seed)
        {
            unchecked
            {
                ulong z = (uint)seed;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                z ^= z >> 31;
                return (z >> 11) * (1d / (1UL << 53));
            }
        }

        /// <summary>
        /// Every package as <paramref name="filter"/> returns it, weights kept; a package it returns null for is
        /// dropped. Null when no package is left; this offer itself when every package comes back unchanged.
        /// </summary>
        internal ContractEffectOffer Filter(Func<ContractEffectPlan, ContractEffectPlan> filter)
        {
            var plans = new List<ContractEffectPlan>(_plans.Length);
            var weights = new List<int>(_plans.Length);
            bool unchanged = true;
            for (int i = 0; i < _plans.Length; i++)
            {
                ContractEffectPlan plan = filter(_plans[i]);
                unchanged &= ReferenceEquals(plan, _plans[i]);
                if (plan == null)
                    continue;
                plans.Add(plan);
                weights.Add(_weights[i].Weight);
            }

            if (unchanged)
                return this;
            return plans.Count == 0 ? null : new ContractEffectOffer(plans, weights);
        }
    }
}
