namespace GloveBallDemo.Core
{
    /// <summary>
    /// Volley's help for a first-time player, one state for the whole play: the tutorial switches it on and the match
    /// keeps it. <see cref="Skill.Jump"/> (spike and block): the jump is automatic and the hand meets the ball more
    /// easily. <see cref="Skill.Receive"/>: forearms under the ball return it to the setter. Each skill switches on after
    /// <see cref="MissesToAssist"/> misses of it in a row; a success starts the count again. Pure logic.
    /// </summary>
    public sealed class VolleyAssist
    {
        public enum Skill { Jump, Receive }

        public const int MissesToAssist = 3;

        private readonly int[] _misses = new int[2];
        private readonly bool[] _on = new bool[2];

        public bool IsOn(Skill skill) => _on[(int)skill];

        /// <summary>Misses of <paramref name="skill"/> in a row since its last success (0 once it is on).</summary>
        public int Misses(Skill skill) => _misses[(int)skill];

        /// <summary>One rep of <paramref name="skill"/>; true when this miss switched its assist on.</summary>
        public bool Report(Skill skill, bool success)
        {
            int index = (int)skill;
            if (_on[index]) return false;
            if (success)
            {
                _misses[index] = 0;
                return false;
            }
            if (++_misses[index] < MissesToAssist) return false;
            TurnOn(skill);
            return true;
        }

        /// <summary>On at once, whatever the count.</summary>
        public void TurnOn(Skill skill)
        {
            _on[(int)skill] = true;
            _misses[(int)skill] = 0;
        }

        /// <summary>A new play of <paramref name="skill"/>: off, and no misses counted.</summary>
        public void Reset(Skill skill)
        {
            _misses[(int)skill] = 0;
            _on[(int)skill] = false;
        }

        /// <summary>
        /// "3, 2, 1" before the jump is called: the number to show <paramref name="secondsToCall"/> before the call, one
        /// per <paramref name="step"/> seconds; 0 when none (further off than three steps, or no call coming: NaN).
        /// </summary>
        public static int CountdownDigit(float secondsToCall, float step)
        {
            if (float.IsNaN(secondsToCall) || secondsToCall <= 0f || step <= 0f || secondsToCall > 3f * step) return 0;
            int digit = (int)System.Math.Ceiling(secondsToCall / step);
            return digit < 1 ? 1 : digit > 3 ? 3 : digit;
        }
    }
}
