// udt_cam.cpp - DJI Osmo (X3/X5) live-view receiver.
//
// The camera exposes a UDT (UDP-based Data Transfer) server on port 9000.
// After the client has been authorized (the camera stores the client MAC and
// verifies it with `arp -a`), the server streams a raw H.264 Annex-B stream.
//
// Usage:
//     udt_cam <camera_ip> <camera_port> [relay_port]
//
// The program listens on 127.0.0.1:<relay_port> (0 = pick a free port),
// prints "LISTEN <port>" on stderr, connects to the camera, and relays the
// H.264 bytes to every local client that connects (fan-out, so several
// players / scripts can consume the same stream).  Diagnostics go to stderr.
//
// Build: see build.ps1 (zig c++ / any MinGW-w64 or MSVC with the UDT sources).

#include "udt.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#include <mutex>
#include <thread>
#include <vector>

#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#include <io.h>
#else
#include <sys/socket.h>
#include <netinet/in.h>
#include <netdb.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#include <unistd.h>
#endif

static double now_ms() {
    struct timespec ts;
    timespec_get(&ts, TIME_UTC);
    return ts.tv_sec * 1000.0 + ts.tv_nsec / 1e6;
}

static std::mutex g_clients_mutex;
static std::vector<int> g_clients;

#ifdef _WIN32
static void close_socket(int fd) { closesocket(fd); }
#else
static void close_socket(int fd) { close(fd); }
#endif

static void drop_client(int fd) {
    close_socket(fd);
}

static void broadcast(const char* data, int len) {
    std::lock_guard<std::mutex> lock(g_clients_mutex);
    for (size_t i = 0; i < g_clients.size();) {
        int fd = g_clients[i];
        int sent = 0;
        bool dead = false;
        while (sent < len) {
            int n = (int)send(fd, data + sent, len - sent, 0);
            if (n <= 0) {
                dead = true;
                break;
            }
            sent += n;
        }
        if (dead) {
            drop_client(fd);
            g_clients.erase(g_clients.begin() + (long)i);
        } else {
            ++i;
        }
    }
}

static int tcp_listen_loopback(int want_port, int* got_port) {
    int fd = (int)socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) return -1;
    int one = 1;
    setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, (const char*)&one, sizeof(one));

    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port = htons((unsigned short)want_port);

    if (bind(fd, (struct sockaddr*)&addr, sizeof(addr)) != 0) {
        fprintf(stderr, "RELAY_BIND_FAILED %d\n", want_port);
        return -1;
    }
    if (listen(fd, 8) != 0) {
        fprintf(stderr, "RELAY_LISTEN_FAILED\n");
        return -1;
    }
    socklen_t len = sizeof(addr);
    if (getsockname(fd, (struct sockaddr*)&addr, &len) == 0) {
        *got_port = ntohs(addr.sin_port);
    } else {
        *got_port = want_port;
    }
    return fd;
}

static void accept_loop(int listen_fd) {
    while (true) {
        int client = (int)accept(listen_fd, NULL, NULL);
        if (client < 0) break;
        int one = 1;
        setsockopt(client, IPPROTO_TCP, TCP_NODELAY, (const char*)&one, sizeof(one));
        {
            std::lock_guard<std::mutex> lock(g_clients_mutex);
            g_clients.push_back(client);
        }
        fprintf(stderr, "RELAY_CLIENT %d\n", client);
        fflush(stderr);
    }
}

int main(int argc, char** argv) {
    if (argc < 3) {
        fprintf(stderr, "usage: udt_cam <camera_ip> <camera_port> [relay_port] [bind_ip]\n");
        return 64;
    }
    const char* ip = argv[1];
    int port = atoi(argv[2]);
    int relay_port = argc > 3 ? atoi(argv[3]) : 0;
    const char* bind_ip = argc > 4 ? argv[4] : NULL;

    UDT::startup();

    int listen_fd = tcp_listen_loopback(relay_port, &relay_port);
    if (listen_fd < 0) return 5;
    fprintf(stderr, "LISTEN %d\n", relay_port);
    fflush(stderr);

    std::thread(accept_loop, listen_fd).detach();

    struct addrinfo hints, *res = NULL;
    memset(&hints, 0, sizeof(hints));
    hints.ai_family = AF_INET;
    hints.ai_socktype = SOCK_STREAM;

    char port_str[16];
    snprintf(port_str, sizeof(port_str), "%d", port);
    if (getaddrinfo(ip, port_str, &hints, &res) != 0) {
        fprintf(stderr, "RESOLVE_FAILED\n");
        return 2;
    }

    UDTSOCKET s = UDT::socket(res->ai_family, res->ai_socktype, res->ai_protocol);
    if (s == UDT::INVALID_SOCK) {
        fprintf(stderr, "SOCKET_FAILED\n");
        return 2;
    }

    if (bind_ip && bind_ip[0]) {
        struct sockaddr_in local;
        memset(&local, 0, sizeof(local));
        local.sin_family = AF_INET;
        local.sin_addr.s_addr = inet_addr(bind_ip);
        local.sin_port = 0;
        if (UDT::ERROR == UDT::bind(s, (struct sockaddr*)&local, sizeof(local))) {
            fprintf(stderr, "BIND_FAILED %s\n", UDT::getlasterror().getErrorMessage());
            return 3;
        }
        fprintf(stderr, "BOUND %s\n", bind_ip);
    }

    int rcvbuf = 8 * 1024 * 1024;
    UDT::setsockopt(s, 0, UDT_RCVBUF, &rcvbuf, sizeof(rcvbuf));
    int rcvtimeo = 15000;
    UDT::setsockopt(s, 0, UDT_RCVTIMEO, &rcvtimeo, sizeof(rcvtimeo));

    double t0 = now_ms();
    if (UDT::ERROR == UDT::connect(s, res->ai_addr, res->ai_addrlen)) {
        fprintf(stderr, "CONNECT_FAILED %s\n", UDT::getlasterror().getErrorMessage());
        return 3;
    }
    fprintf(stderr, "CONNECTED %.1fms\n", now_ms() - t0);
    fflush(stderr);
    freeaddrinfo(res);

    static char buf[65536];
    long long total = 0;
    double t_start = now_ms();
    double t_last = t_start;
    long long last_bytes = 0;

    while (true) {
        int r = UDT::recv(s, buf, sizeof(buf), 0);
        if (r <= 0) {
            fprintf(stderr, "RECV_ERR %d %s\n", r, UDT::getlasterror().getErrorMessage());
            break;
        }
        broadcast(buf, r);
        total += r;

        double tn = now_ms();
        if (tn - t_last >= 1000.0) {
            double secs = (tn - t_last) / 1000.0;
            fprintf(stderr, "STAT bytes=%lld rate=%.0fKB/s elapsed=%.1fs\n",
                    total, (total - last_bytes) / 1024.0 / secs, (tn - t_start) / 1000.0);
            fflush(stderr);
            t_last = tn;
            last_bytes = total;
        }
    }

    UDT::close(s);
    UDT::cleanup();
    fprintf(stderr, "DONE total=%lld\n", total);
    return total > 0 ? 0 : 4;
}
