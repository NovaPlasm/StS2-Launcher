package com.godot.game.steam.cloud;

import android.content.Context;
import in.dragonbra.javasteam.networking.steam3.ProtocolTypes;
import in.dragonbra.javasteam.steam.discovery.FileServerListProvider;
import in.dragonbra.javasteam.steam.discovery.ServerRecord;
import in.dragonbra.javasteam.steam.discovery.SmartCMServerList;
import org.junit.After;
import org.junit.Before;
import org.junit.Test;
import org.junit.runner.RunWith;
import org.robolectric.RobolectricTestRunner;
import org.robolectric.RuntimeEnvironment;
import org.robolectric.annotation.Config;

import java.io.File;
import java.io.IOException;
import java.util.ArrayList;
import java.util.List;

import top.apricityx.workshop.steam.protocol.SteamServerPreference;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.assertThrows;

@RunWith(RobolectricTestRunner.class)
@Config(manifest = Config.NONE, sdk = 35, shadows = com.godot.game.AndroidLinuxTestShadow.class)
public class SteamCloudEndpointTest {
    // Made-up names under Steam's domain. The dialers here are fakes, so nothing is ever contacted.
    private static final String FIRST = "cm1.invalid.steamserver.net";
    private static final String SECOND = "cm2.invalid.steamserver.net";
    private static final String FALLBACK = "cm3.invalid.steamserver.net";
    private String defaultServer;
    private Sts2SteamCloudClient client;
    private FileServerListProvider serverList;

    @Before public void setUp() {
        defaultServer = SmartCMServerList.getDefaultServerWebSocket();
        SmartCMServerList.setDefaultServerWebSocket(FALLBACK + ":443");
        Context context = RuntimeEnvironment.getApplication();
        client = new Sts2SteamCloudClient(context);
        serverList = new FileServerListProvider(new File(context.getFilesDir(),
            "steam/steam-cloud/steam-cm-server-list.bin"));
    }

    @After public void tearDown() {
        if (client != null) {
            client.close();
        }
        SmartCMServerList.setDefaultServerWebSocket(defaultServer);
    }

    @Test public void steamNameIsDialledByNameSoItsCertificateIsChecked() throws Exception {
        serverList.updateServerList(List.of(server(FIRST, 27020)));
        assertEndpoint(select(), FIRST, 27020);
    }

    @Test public void addressesAndForeignHostsAreNeverDialled() throws Exception {
        List<ServerRecord> refused = List.of(server("192.0.2.2", 443), server("64:ff9b::c000:201", 443),
            server("evil.invalid", 443), server("steamserver.net.evil.invalid", 443), server(FIRST, 80));
        serverList.updateServerList(refused);
        assertEndpoint(select(), FALLBACK, 443);
        List<SteamCloudCm.Candidate> candidates = new ArrayList<>();
        for (ServerRecord record : refused) candidates.add(new SteamCloudCm.Candidate(record.getEndpoint(), "refused"));
        assertThrows(IOException.class, () -> new SteamCloudCm(new SteamServerPreference()).connect(candidates,
            System.nanoTime(), (record, source, timeout) -> { throw new AssertionError("dialled " + record.getHost()); }));
    }

    @Test public void persistedNameCanBeSelectedAfterRestart() throws Exception {
        client.persistResolvedWebSocketEndpoint(server(SECOND, 27021));
        client.close();
        client = new Sts2SteamCloudClient(RuntimeEnvironment.getApplication());
        // A TCP-only list has no WebSocket candidate, so selection must use the saved endpoint.
        serverList.updateServerList(List.of(ServerRecord.createServer(FIRST, 27017, ProtocolTypes.TCP)));
        assertEndpoint(select(), SECOND, 27021);
    }

    @Test public void addressSavedByAnOlderVersionIsIgnored() throws Exception {
        File saved = new File(RuntimeEnvironment.getApplication().getFilesDir(),
            "steam/steam-cloud/last-websocket-cm-endpoint.txt");
        java.nio.file.Files.write(saved.toPath(), "192.0.2.2:27021\n".getBytes(java.nio.charset.StandardCharsets.UTF_8));
        serverList.updateServerList(List.of(ServerRecord.createServer(FIRST, 27017, ProtocolTypes.TCP)));
        assertEndpoint(select(), FALLBACK, 443);
    }

    @Test public void expiredBudgetAndCancellationNeverDialAnotherEndpoint() throws Exception {
        SteamCloudCm cm = new SteamCloudCm(new SteamServerPreference());
        List<SteamCloudCm.Candidate> candidates = List.of(
            new SteamCloudCm.Candidate(java.net.InetSocketAddress.createUnresolved(FIRST, 443), "first"),
            new SteamCloudCm.Candidate(java.net.InetSocketAddress.createUnresolved(SECOND, 443), "next"));
        assertThrows(java.net.SocketTimeoutException.class, () -> cm.connect(candidates,
            System.nanoTime() - java.util.concurrent.TimeUnit.MINUTES.toNanos(1),
            (record, source, timeout) -> { throw new AssertionError("budget exhausted"); }));
        List<String> attempts = new ArrayList<>();
        assertThrows(InterruptedException.class, () -> cm.connect(candidates, System.nanoTime(), (record, source, timeout) -> {
            attempts.add(source);
            throw new InterruptedException();
        }));
        assertEquals(List.of("first"), attempts);
    }

    @Test public void failedCmCandidateFallsThroughToHealthyCandidate() throws Exception {
        SteamCloudCm cm = new SteamCloudCm(new SteamServerPreference());
        List<SteamCloudCm.Candidate> candidates = List.of(
            new SteamCloudCm.Candidate(java.net.InetSocketAddress.createUnresolved(FIRST, 443), "bad"),
            new SteamCloudCm.Candidate(java.net.InetSocketAddress.createUnresolved(SECOND, 443), "healthy")
        );
        List<String> attempts = new ArrayList<>();
        ServerRecord connected = cm.connect(candidates, System.nanoTime(), (record, source, timeout) -> {
            attempts.add(source);
            if ("bad".equals(source)) throw new IOException("candidate unavailable");
        });
        assertEquals(List.of("bad", "healthy"), attempts);
        assertEndpoint(connected, SECOND, 443);
    }

    private ServerRecord select() throws Exception {
        SteamCloudCm selector = new SteamCloudCm(new SteamServerPreference());
        return selector.connect(client.candidates(selector), System.nanoTime(), (record, source, timeout) -> {
            assertTrue(timeout > 0 && timeout <= SteamCloudCm.HANDSHAKE_MS);
        });
    }

    private static ServerRecord server(String host, int port) {
        return ServerRecord.createServer(host, port, ProtocolTypes.WEB_SOCKET);
    }

    private static void assertEndpoint(ServerRecord record, String host, int port) {
        assertEquals(host, record.getHost());
        assertEquals(port, record.getPort());
        assertEquals(java.util.EnumSet.of(ProtocolTypes.WEB_SOCKET), record.getProtocolTypes());
    }
}
