using System;
using UnityEngine;

namespace GloveBallDemo.Runtime
{
    /// <summary>
    /// Observation only: every place this game starts a sound reports it here just before it plays, so a recording (the
    /// Scene recording's game-audio.jsonl) can list what the player heard. Nothing in the game listens; the sound itself
    /// is unchanged.
    /// </summary>
    public static class GameAudioTap
    {
        public enum Kind { Sfx, Voice, Ambient }

        /// <summary>
        /// A sound starts on <c>source</c>: <c>clip</c> at <c>volumeScale</c> (PlayOneShot's), or the source's own clip
        /// (Play, volumeScale 1; a looping source loops it).
        /// </summary>
        public static event Action<AudioSource, AudioClip, float, Kind> Started;

        /// <summary>Before <c>source.PlayOneShot(clip, volumeScale)</c>.</summary>
        public static void OneShot(AudioSource source, AudioClip clip, float volumeScale = 1f, Kind kind = Kind.Sfx)
            => Started?.Invoke(source, clip, volumeScale, kind);

        /// <summary>Before <c>source.Play()</c>.</summary>
        public static void Play(AudioSource source, Kind kind = Kind.Sfx)
            => Started?.Invoke(source, source != null ? source.clip : null, 1f, kind);
    }
}
