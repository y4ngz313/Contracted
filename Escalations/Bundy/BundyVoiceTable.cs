using System;

namespace Y4NGZCompany.Escalations.Bundy
{
    // #2194: the Stranger's voice clips, by cue, in wire order. The host picks a slot index and
    // sends it; every peer resolves the same index to the same name. A peer that lacks a clip
    // keeps an empty slot there, so indices never shift between peers and a host without the
    // voice clips still sends the cue to peers that have them. Append only: never reorder or
    // remove an entry, or mixed-version lobbies play different lines.
    internal static class BundyVoiceTable
    {
        private static readonly string[] s_hurt = { "hurt_01", "hurt_02", "hurt_03" };
        private static readonly string[] s_knockdownScream = { "knockdown_scream_01", "knockdown_scream_02" };
        private static readonly string[] s_knockdownRecover = { "knockdown_recover" };
        // Reactions: 2026-07-30 v2 (Adobe enhanced-speech) remasters chosen over v1 originals.
        private static readonly string[] s_reaction = { "reaction_masked_01", "reaction_masked_02", "reaction_wtf" };
        private static readonly string[] s_search =
        {
            "search_big_strong_man",
            "search_mystery_mr_e",
            "search_where_am_i",
            "search_bigfoot_coming",
            "search_lost_squad",
            "search_where_dave",
            "search_where_is_he",
            "search_hello",
            "search_heavy_breath",
        };
        private static readonly string[] s_rant =
        {
            "rant_bad_grade",
            "rant_circle_no_cube",
            "rant_coins",
            "rant_griefed_server",
            "rant_ladies",
            "rant_social_media_star",
            "rant_tone_1",
            "rant_tone_2",
            "rant_y4ngz_rapper",
        };
        private static readonly string[] s_spot =
        {
            "spot_help_you",
            "spot_good_in_the_hood",
            "spot_hey_guys",
            "spot_one_interesting_thing",
            "spot_real_work",
            "spot_star_spot",
            "spot_whats_going_on",
            "spot_whats_going_on_2",
            "spot_who_are_you",
        };
        // Finisher: v2 remasters for deserved_it/evil_laugh/gonna_wanna_see_this; asleep_you_go
        // stays on the v1 WAV because its only v2 source is a lossy MP3.
        private static readonly string[] s_finisherVocal =
        {
            "finisher_asleep_you_go",
            "finisher_deserved_it",
            "finisher_evil_laugh",
            "finisher_gonna_wanna_see_this",
        };
        private static readonly string[] s_attackVocal = { "attack_box_dirt", "attack_with_me_against_me", "attack_he_knows" };
        // search_heavy_breath is deliberately shared with the Search pool: it is a non-verbal
        // breath, not a spoken line, so the no-double-pool rule for lines doesn't apply.
        private static readonly string[] s_grunt = { "grunt_01", "grunt_02", "search_heavy_breath" };

        // The cue's clip names in slot order; empty for a cue that has no voice table.
        internal static string[] Names(BundyAudioCue cue)
        {
            switch (cue)
            {
                case BundyAudioCue.Hurt:
                    return s_hurt;
                case BundyAudioCue.KnockdownScream:
                    return s_knockdownScream;
                case BundyAudioCue.KnockdownRecover:
                    return s_knockdownRecover;
                case BundyAudioCue.Reaction:
                    return s_reaction;
                case BundyAudioCue.Search:
                    return s_search;
                case BundyAudioCue.Rant:
                    return s_rant;
                case BundyAudioCue.Spot:
                    return s_spot;
                case BundyAudioCue.FinisherVocal:
                    return s_finisherVocal;
                case BundyAudioCue.AttackVocal:
                    return s_attackVocal;
                case BundyAudioCue.Grunt:
                    return s_grunt;
                default:
                    return Array.Empty<string>();
            }
        }

        // Each slot's master length in seconds, rounded up, in the same order: how long the line holds
        // the voice channel on a host that lacks the clip.
        private static readonly float[] s_hurtSeconds = { 4.02f, 3.53f, 4.14f };
        private static readonly float[] s_knockdownScreamSeconds = { 3.14f, 6.98f };
        private static readonly float[] s_knockdownRecoverSeconds = { 4.48f };
        private static readonly float[] s_reactionSeconds = { 6.72f, 4.20f, 1.78f };
        private static readonly float[] s_searchSeconds = { 5.71f, 2.55f, 3.23f, 3.20f, 1.34f, 1.78f, 0.81f, 0.79f, 1.76f };
        private static readonly float[] s_rantSeconds = { 12.62f, 5.46f, 1.13f, 8.57f, 7.58f, 23.93f, 1.13f, 1.31f, 4.37f };
        private static readonly float[] s_spotSeconds = { 1.55f, 1.49f, 1.00f, 2.67f, 2.59f, 2.23f, 1.08f, 1.26f, 2.46f };
        private static readonly float[] s_finisherVocalSeconds = { 2.75f, 1.50f, 2.68f, 2.24f };
        private static readonly float[] s_attackVocalSeconds = { 1.84f, 4.24f, 2.52f };
        private static readonly float[] s_gruntSeconds = { 1.26f, 0.66f, 1.76f };

        // The master length of the cue's slot, or 0 for a cue without a voice table or a slot past it.
        internal static float Seconds(BundyAudioCue cue, int index)
        {
            float[] seconds;
            switch (cue)
            {
                case BundyAudioCue.Hurt:
                    seconds = s_hurtSeconds;
                    break;
                case BundyAudioCue.KnockdownScream:
                    seconds = s_knockdownScreamSeconds;
                    break;
                case BundyAudioCue.KnockdownRecover:
                    seconds = s_knockdownRecoverSeconds;
                    break;
                case BundyAudioCue.Reaction:
                    seconds = s_reactionSeconds;
                    break;
                case BundyAudioCue.Search:
                    seconds = s_searchSeconds;
                    break;
                case BundyAudioCue.Rant:
                    seconds = s_rantSeconds;
                    break;
                case BundyAudioCue.Spot:
                    seconds = s_spotSeconds;
                    break;
                case BundyAudioCue.FinisherVocal:
                    seconds = s_finisherVocalSeconds;
                    break;
                case BundyAudioCue.AttackVocal:
                    seconds = s_attackVocalSeconds;
                    break;
                case BundyAudioCue.Grunt:
                    seconds = s_gruntSeconds;
                    break;
                default:
                    return 0f;
            }

            return index >= 0 && index < seconds.Length ? seconds[index] : 0f;
        }

        private static System.Collections.Generic.HashSet<string> s_all;

        // Whether a clip name belongs to any voice table.
        internal static bool IsVoiceName(string name)
        {
            if (s_all == null)
            {
                var all = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string[] table in new[] { s_hurt, s_knockdownScream, s_knockdownRecover, s_reaction, s_search, s_rant, s_spot, s_finisherVocal, s_attackVocal, s_grunt })
                    all.UnionWith(table);
                s_all = all;
            }

            return !string.IsNullOrEmpty(name) && s_all.Contains(name);
        }

        // One slot per name, in table order. A name the loader cannot resolve leaves its slot
        // null: the pool keeps the table's length whatever is installed.
        internal static T[] Fill<T>(string[] names, Func<string, T> load, out int missing) where T : class
        {
            var slots = new T[names.Length];
            missing = 0;
            for (int i = 0; i < names.Length; i++)
            {
                slots[i] = load(names[i]);
                if (slots[i] == null)
                    missing++;
            }

            return slots;
        }
    }
}
