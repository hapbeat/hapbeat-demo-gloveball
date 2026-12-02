using GloveBallDemo.Core;
using NUnit.Framework;
using Skill = GloveBallDemo.Core.VolleyAssist.Skill;

namespace GloveBallDemo.Tests
{
    /// <summary>The help for a first-time player (pure logic): three misses in a row switch it on, and the jump's count.</summary>
    public class VolleyAssistTests
    {
        [Test]
        public void ThreeMissesInARowSwitchTheHelpOnOnce()
        {
            var assist = new VolleyAssist();
            Assert.That(assist.Report(Skill.Jump, false), Is.False);
            Assert.That(assist.Report(Skill.Jump, false), Is.False);
            Assert.That(assist.Misses(Skill.Jump), Is.EqualTo(2));
            Assert.That(assist.Report(Skill.Jump, false), Is.True, "The third miss in a row switches it on.");
            Assert.That(assist.IsOn(Skill.Jump), Is.True);
            Assert.That(assist.Report(Skill.Jump, false), Is.False, "Only once: it stays on.");
            Assert.That(assist.Report(Skill.Jump, true), Is.False);
            Assert.That(assist.IsOn(Skill.Jump), Is.True, "A success does not switch it off again.");
            Assert.That(assist.IsOn(Skill.Receive), Is.False, "Each skill on its own.");
        }

        [Test]
        public void ASuccessStartsTheCountAgain()
        {
            var assist = new VolleyAssist();
            assist.Report(Skill.Receive, false);
            assist.Report(Skill.Receive, false);
            assist.Report(Skill.Receive, true);
            Assert.That(assist.Misses(Skill.Receive), Is.Zero);
            Assert.That(assist.Report(Skill.Receive, false), Is.False);
            Assert.That(assist.Report(Skill.Receive, false), Is.False);
            Assert.That(assist.IsOn(Skill.Receive), Is.False, "Two in a row after the success: not yet.");
            Assert.That(assist.Report(Skill.Receive, false), Is.True);
        }

        [Test]
        public void ANewPlayResetsOnlyItsSkill()
        {
            var assist = new VolleyAssist();
            assist.TurnOn(Skill.Jump);
            assist.TurnOn(Skill.Receive);
            assist.Reset(Skill.Jump);
            Assert.That(assist.IsOn(Skill.Jump), Is.False);
            Assert.That(assist.IsOn(Skill.Receive), Is.True);
            assist.Report(Skill.Jump, false);
            assist.Reset(Skill.Jump);
            Assert.That(assist.Misses(Skill.Jump), Is.Zero);
        }

        [TestCase(1.6f, 0)]
        [TestCase(1.5f, 3)]
        [TestCase(1.01f, 3)]
        [TestCase(1f, 2)]
        [TestCase(.6f, 2)]
        [TestCase(.5f, 1)]
        [TestCase(.01f, 1)]
        [TestCase(0f, 0)]
        [TestCase(float.NaN, 0)]
        public void TheCountShowsThreeTwoOneBeforeTheCall(float secondsToCall, int digit)
        {
            Assert.That(VolleyAssist.CountdownDigit(secondsToCall, .5f), Is.EqualTo(digit));
        }
    }
}
