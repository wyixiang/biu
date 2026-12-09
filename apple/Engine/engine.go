package main

import (
	"net"
	"net/http"
	"os"
	"path/filepath"
	"sync"
	"time"

	"github.com/metacubex/mihomo/component/profile/cachefile"
	"github.com/metacubex/mihomo/constant"
	"github.com/metacubex/mihomo/hub"
	"github.com/metacubex/mihomo/hub/executor"
	"github.com/metacubex/mihomo/hub/route"
	"github.com/metacubex/mihomo/listener"
	singtun "github.com/metacubex/mihomo/listener/sing_tun"
	"github.com/metacubex/mihomo/tunnel"
)

var engine struct {
	sync.Mutex
	running    bool
	tun        *singtun.Listener
	controller string
}

func startEngine(home, configuration string, fd int) int {
	engine.Lock()
	defer engine.Unlock()
	if engine.running {
		return 1
	}
	data, err := os.ReadFile(configuration)
	if err != nil || len(data) > 256*1024 {
		return 2
	}
	cacheName := "probe-cache"
	if fd >= 0 {
		cacheName = "tunnel-cache"
	}
	cacheRoot := filepath.Join(filepath.Dir(home), cacheName)
	if err := os.MkdirAll(cacheRoot, 0700); err != nil {
		return 2
	}
	// Mihomo opens its cache once per process. Keep it out of disposable sessions.
	constant.SetHomeDir(cacheRoot)
	cachefile.Cache()
	constant.SetHomeDir(home)
	cfg, err := executor.ParseWithBytes(data)
	if err != nil {
		return 3
	}
	address := cfg.Controller.ExternalController
	host, _, err := net.SplitHostPort(address)
	if err != nil || host != "127.0.0.1" || cfg.Controller.Secret == "" {
		return 3
	}
	options := cfg.General.Tun
	options.Enable = fd >= 0
	options.AutoRoute = false
	options.AutoRedirect = false
	options.AutoDetectInterface = false
	options.RecvMsgX = false
	options.SendMsgX = false
	cfg.General.Tun.Enable = false

	// Verify that the port is vacant before transferring it to Mihomo.
	reservation, err := net.Listen("tcp", address)
	if err != nil {
		return 4
	}
	_ = reservation.Close()
	hub.ApplyConfig(cfg)
	engine.running = true
	engine.controller = address
	if !waitForController(address, cfg.Controller.Secret) {
		releaseEngine()
		return 4
	}
	if fd >= 0 {
		engine.tun, err = attachTun(options, fd)
		if err != nil {
			releaseEngine()
			return 5
		}
	}
	return 0
}

func waitForController(address, secret string) bool {
	client := &http.Client{
		Transport: &http.Transport{DisableKeepAlives: true},
		Timeout:   200 * time.Millisecond,
	}
	request, err := http.NewRequest("GET", "http://"+address+"/version", nil)
	if err != nil {
		return false
	}
	request.Header.Set("Authorization", "Bearer "+secret)
	deadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		response, err := client.Do(request)
		if err == nil {
			_ = response.Body.Close()
			return response.StatusCode == http.StatusOK
		}
		time.Sleep(20 * time.Millisecond)
	}
	return false
}

func stopEngine() {
	engine.Lock()
	defer engine.Unlock()
	releaseEngine()
}

func releaseEngine() {
	if !engine.running {
		return
	}
	if engine.tun != nil {
		_ = engine.tun.Close()
	}
	route.ReCreateServer(&route.Config{})
	tunnel.OnSuspend()
	listener.PatchTunnel(nil, tunnel.Tunnel)
	executor.Shutdown()
	// Mihomo stops its controller on a separate goroutine.
	deadline := time.Now().Add(time.Second)
	for time.Now().Before(deadline) {
		conn, err := net.DialTimeout("tcp", engine.controller, 50*time.Millisecond)
		if err != nil {
			break
		}
		_ = conn.Close()
		time.Sleep(10 * time.Millisecond)
	}
	engine.tun, engine.controller, engine.running = nil, "", false
}

func main() {}
