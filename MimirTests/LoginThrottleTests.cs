/*
 * Copyright (c) 2010-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of Vanaheimr Mimir <https://www.github.com/Vanaheimr/Mimir>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The brake on guessing: an IPv6 address counts with its /64, an IPv4
    /// address written as IPv6 as itself, and only time forgets.
    /// </summary>
    [TestFixture]
    public class LoginThrottleTests
    {

        [TestCase("192.0.2.7",                                  "192.0.2.7")]
        [TestCase("::ffff:192.0.2.7",                           "192.0.2.7")]
        [TestCase("2001:db8:1:2:3:4:5:6",                       "2001:db8:1:2::/64")]
        [TestCase("2001:0db8:0001:0002:aaaa:bbbb:cccc:dddd",     "2001:db8:1:2::/64")]
        [TestCase("fe80:0000:0000:0000:0000:0000:0000:0001%7",  "fe80::/64")]
        [TestCase("[::1]",                                      "::/64")]
        [TestCase("somewhere",                                  "somewhere")]
        public void AnAddress_CountsAs(String Address, String Expected)

            => Assert.That(LoginThrottle.KeyOf(Address), Is.EqualTo(Expected));

        [Test]
        public void TheAddressesOfOneSlash64_ShareTheirCount()
        {

            var clock    = new TestClock();
            var throttle = new LoginThrottle(clock);

            // Every guess from another address of the same network.
            for (var i = 0; i < LoginThrottle.FreeAttempts; i++)
                throttle.Failed($"2001:db8:1:2::{i + 1:x}");

            Assert.Multiple(() => {
                Assert.That(throttle.IsBlocked("2001:db8:1:2:ffff::99", out var wait), Is.True, "the next address of that /64 waits");
                Assert.That(wait,                                                     Is.EqualTo(TimeSpan.FromSeconds(1)));
                Assert.That(throttle.IsBlocked("2001:db8:1:3::1",       out _),        Is.False, "the next /64 does not");
                Assert.That(throttle.IsBlocked("192.0.2.7",             out _),        Is.False);
            });

            for (var i = 0; i < LoginThrottle.FreeAttempts; i++)
                throttle.Failed("::ffff:192.0.2.7");

            Assert.That(throttle.IsBlocked("192.0.2.7", out _), Is.True, "an IPv4 address written as IPv6 is that IPv4 address");

        }

        [Test]
        public void OnlyTime_ForgetsTheCount()
        {

            var clock    = new TestClock();
            var throttle = new LoginThrottle(clock);

            for (var i = 0; i < LoginThrottle.FreeAttempts + 2; i++)
                throttle.Failed("192.0.2.7");

            Assert.That(throttle.IsBlocked("192.0.2.7", out var wait), Is.True);
            Assert.That(wait,                                          Is.EqualTo(TimeSpan.FromSeconds(4)));

            // A quarter of an hour without a wrong one.
            clock.Now += LoginThrottle.MaxDelay;

            Assert.That(throttle.IsBlocked("192.0.2.7", out _), Is.False);

            throttle.Failed("192.0.2.7");

            Assert.That(throttle.IsBlocked("192.0.2.7", out _), Is.False, "counted from one again");

        }

    }

}
