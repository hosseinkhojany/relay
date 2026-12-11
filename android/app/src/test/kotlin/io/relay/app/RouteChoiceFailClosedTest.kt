package io.relay.app

import io.relay.app.core.RouteChoice
import io.relay.app.core.RouteChoice.Why
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * The route when the VPN is required: ADB USB sessions
 * (/shared/egress-status.md). The one rule under test is that no input ever
 * produces the phone's regular connection.
 */
class RouteChoiceFailClosedTest {

    private val proxy = "127.0.0.1:10808"
    private val vpn = 432902426637L

    private fun choose(
        manual: String = "",
        automatic: Boolean = true,
        inside: Boolean,
        found: String? = null,
        handle: Long? = if (inside) vpn else null,
    ) = RouteChoice.choose(manual, automatic, inside, found, requireVpn = true, vpnNetworkHandle = handle)

    @Test
    fun `inside the VPN, flows are pinned to that VPN`() {
        val route = choose(inside = true)
        assertEquals(RouteChoice.Route("vpn:$vpn", Why.VPN_PINNED), route)
        assertTrue(route.pinned)
        assertFalse(route.viaProxy)
    }

    @Test
    fun `no VPN at all means nothing is forwarded`() {
        val route = choose(inside = false)
        assertEquals(RouteChoice.Route(RouteChoice.BLOCK_SPEC, Why.BLOCKED), route)
        assertTrue(route.blocked)
    }

    @Test
    fun `automatic off does not bring back the phone's route`() {
        assertEquals(Why.BLOCKED, choose(automatic = false, inside = false).why)
        assertEquals(Why.VPN_PINNED, choose(automatic = false, inside = true).why)
    }

    @Test
    fun `a found proxy is not used when automatic is off`() {
        assertEquals(Why.BLOCKED, choose(automatic = false, inside = false, found = proxy).why)
    }

    @Test
    fun `excluded from the VPN with its proxy answering, the proxy carries it`() {
        assertEquals(RouteChoice.Route(proxy, Why.VPN_PROXY), choose(inside = false, found = proxy))
    }

    @Test
    fun `a typed proxy is still the person's word`() {
        assertEquals(Why.MANUAL, choose(manual = "127.0.0.1:7890", inside = false).why)
    }

    @Test
    fun `inside a VPN with no handle is blocked, not the plain route`() {
        assertEquals(Why.BLOCKED, choose(inside = true, handle = null).why)
        assertEquals(Why.BLOCKED, choose(inside = true, handle = 0L).why)
    }

    @Test
    fun `no input reaches the phone's regular connection`() {
        for (automatic in listOf(true, false)) {
            for (inside in listOf(true, false)) {
                for (found in listOf(null, proxy)) {
                    for (handle in listOf(null, 0L, vpn)) {
                        val route = choose(automatic = automatic, inside = inside, found = found, handle = handle)
                        assertTrue("$automatic $inside $found $handle -> $route", route.failsClosed)
                        assertTrue(route.proxy.isNotEmpty())
                    }
                }
            }
        }
    }

    @Test
    fun `without the requirement nothing changes`() {
        assertEquals(
            RouteChoice.Route("", Why.NO_PROXY),
            RouteChoice.choose("", true, false, null, requireVpn = false, vpnNetworkHandle = null),
        )
        assertEquals(
            RouteChoice.Route("", Why.RELAY_IN_VPN),
            RouteChoice.choose("", true, true, null, requireVpn = false, vpnNetworkHandle = vpn),
        )
    }

    @Test
    fun `the VPN dropping blocks at once`() {
        val switcher = RouteChoice.Switcher()
        switcher.next("", true, true, null, requireVpn = true, vpnNetworkHandle = vpn)
        val next = switcher.next("", true, false, null, requireVpn = true, vpnNetworkHandle = null)
        assertEquals(Why.BLOCKED, next?.why)
    }

    @Test
    fun `the VPN coming back as a new network is pinned to the new one`() {
        val switcher = RouteChoice.Switcher()
        switcher.next("", true, true, null, requireVpn = true, vpnNetworkHandle = vpn)
        val next = switcher.next("", true, true, null, requireVpn = true, vpnNetworkHandle = vpn + 1)
        assertEquals("vpn:${vpn + 1}", next?.proxy)
    }

    @Test
    fun `a proxy that misses once is held, then blocked, never the bare route`() {
        val switcher = RouteChoice.Switcher()
        switcher.next("", true, false, proxy, requireVpn = true)
        assertNull(switcher.next("", true, false, null, requireVpn = true))
        assertEquals(Why.BLOCKED, switcher.next("", true, false, null, requireVpn = true)?.why)
    }

    @Test
    fun `only the regular-connection routes fail open`() {
        assertFalse(RouteChoice.Route("", Why.NO_PROXY).failsClosed)
        assertFalse(RouteChoice.Route("", Why.RELAY_IN_VPN).failsClosed)
        assertFalse(RouteChoice.Route("", Why.AUTOMATIC_OFF).failsClosed)
        assertTrue(RouteChoice.Route(proxy, Why.VPN_PROXY).failsClosed)
        assertTrue(RouteChoice.Route(RouteChoice.BLOCK_SPEC, Why.BLOCKED).failsClosed)
        assertTrue(RouteChoice.Route(RouteChoice.vpnSpec(vpn), Why.VPN_PINNED).failsClosed)
    }
}
