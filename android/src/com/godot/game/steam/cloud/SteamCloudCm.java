package com.godot.game.steam.cloud;

import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.SocketTimeoutException;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.TimeoutException;
import java.util.concurrent.Callable;
import java.util.concurrent.FutureTask;
import java.util.concurrent.ForkJoinPool;

import in.dragonbra.javasteam.networking.steam3.ProtocolTypes;
import in.dragonbra.javasteam.steam.discovery.ServerRecord;
import in.dragonbra.javasteam.steam.discovery.SmartCMServerList;
import top.apricityx.workshop.steam.protocol.SteamLoginCmKt;
import top.apricityx.workshop.steam.protocol.SteamServerPreference;

/** Orders only Steam directory candidates and bounded local fallbacks. */
final class SteamCloudCm {
    static final long CONNECT_BUDGET_MS = 40_000L;
    static final long HANDSHAKE_MS = 7_000L;
    private static final int MAX_DIRECTORY_SERVERS = 4;
    private static final long LOOKUP_MS = 5_000L;

    static final class Candidate {
        final InetSocketAddress endpoint;
        final String source;
        Candidate(InetSocketAddress endpoint, String source) { this.endpoint = endpoint; this.source = source; }
        String key() { return formatHostPort(endpoint.getHostString().toLowerCase(Locale.ROOT), endpoint.getPort()); }
    }

    private final SteamServerPreference routes;
    SteamCloudCm(SteamServerPreference routes) { this.routes = routes; }

    List<Candidate> candidates(SmartCMServerList directory, String cache) throws InterruptedException {
        List<Candidate> servers = new ArrayList<>();
        try {
            for (ServerRecord record : lookup(directory::getAllEndPoints, LOOKUP_MS)) {
                InetSocketAddress endpoint = record.getEndpoint();
                if (record.getProtocolTypes().contains(ProtocolTypes.WEB_SOCKET) && isSteamHost(endpoint)) {
                    servers.add(new Candidate(endpoint, "Steam server list"));
                }
            }
        } catch (IOException ignored) { }
        servers.sort(Comparator.comparingInt(server -> server.endpoint.getPort() == 443 ? 0 : 1));
        List<Candidate> result = new ArrayList<>(MAX_DIRECTORY_SERVERS + 2);
        Set<String> seen = new HashSet<>();
        for (Candidate server : routes.order(servers, Candidate::key)) {
            if (seen.add(server.key())) result.add(server);
            if (result.size() == MAX_DIRECTORY_SERVERS) break;
        }
        addFallback(result, seen, cache, "Cached websocket CM");
        addFallback(result, seen, SmartCMServerList.getDefaultServerWebSocket(), "JavaSteam default websocket CM");
        return result;
    }

    private static void addFallback(List<Candidate> result, Set<String> seen, String address, String source) {
        String authority = address == null ? "" : address.trim().toLowerCase(Locale.ROOT);
        if (!SteamLoginCmKt.isSteamCmAuthority(authority)) return;
        int colon = authority.lastIndexOf(':');
        Candidate candidate = new Candidate(InetSocketAddress.createUnresolved(
            authority.substring(0, colon), Integer.parseInt(authority.substring(colon + 1))), source);
        if (seen.add(candidate.key())) result.add(candidate);
    }

    static boolean isSteamHost(InetSocketAddress endpoint) {
        return SteamLoginCmKt.isSteamCmAuthority(
            formatHostPort(endpoint.getHostString().toLowerCase(Locale.ROOT), endpoint.getPort()));
    }

    interface Dialer { void connect(ServerRecord record, String source, long timeoutMs) throws IOException, InterruptedException; }

    ServerRecord connect(List<Candidate> candidates, long startedNs, Dialer dialer) throws IOException, InterruptedException {
        int tried = 0;
        IOException lastFailure = null;
        for (Candidate candidate : candidates) {
            if (Thread.currentThread().isInterrupted()) throw new InterruptedException();
            InetSocketAddress endpoint = candidate.endpoint;
            if (!isSteamHost(endpoint)) continue;
            long lookupMs = Math.min(LOOKUP_MS, remainingMs(startedNs));
            try {
                // Dial by name, never by address: JavaSteam's TLS checks the certificate against
                // the host it is given, and accepts any trusted certificate for a bare IP.
                ServerRecord record = lookup(() -> ServerRecord.createServer(
                    endpoint.getHostString(), endpoint.getPort(), ProtocolTypes.WEB_SOCKET), lookupMs);
                long timeoutMs = Math.min(HANDSHAKE_MS, remainingMs(startedNs));
                tried++;
                dialer.connect(record, candidate.source, timeoutMs);
                routes.reachable(candidate.key());
                return record;
            } catch (IOException error) {
                routes.unavailable(candidate.key());
                lastFailure = error;
            }
        }
        throw new IOException("Unable to connect to Steam websocket CM (" + tried + " endpoints).", lastFailure);
    }

    private static long remainingMs(long startedNs) throws SocketTimeoutException {
        long left = CONNECT_BUDGET_MS - TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - startedNs);
        if (left <= 0) throw new SocketTimeoutException("Steam CM connection timed out.");
        return left;
    }

    private static <T> T lookup(Callable<T> work, long timeoutMs) throws IOException, InterruptedException {
        FutureTask<T> future = new FutureTask<>(work);
        ForkJoinPool.commonPool().execute(future);
        try { return future.get(timeoutMs, TimeUnit.MILLISECONDS); }
        catch (TimeoutException error) { throw new SocketTimeoutException("Steam CM lookup timed out."); }
        catch (ExecutionException error) { throw new IOException("Steam CM lookup failed.", error.getCause()); }
        finally { future.cancel(false); }
    }

    static String formatHostPort(String host, int port) {
        if (host.indexOf(':') >= 0 && !host.startsWith("[")) host = '[' + host + ']';
        return host + ':' + port;
    }
}
