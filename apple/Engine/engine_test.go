package main

import (
	"encoding/json"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"testing"

	"github.com/metacubex/mihomo/component/profile/cachefile"
)

func TestControllerRestart(t *testing.T) {
	root := t.TempDir()
	defer func() {
		stopEngine()
		if cache := cachefile.Cache(); cache.DB != nil {
			_ = cache.Close()
		}
	}()
	for _, secret := range []string{"test-first", "test-second"} {
		listener, err := net.Listen("tcp", "127.0.0.1:0")
		if err != nil {
			t.Fatal(err)
		}
		address := listener.Addr().String()
		_ = listener.Close()
		home, err := os.MkdirTemp(root, "session-")
		if err != nil {
			t.Fatal(err)
		}
		config := map[string]any{
			"external-controller": address,
			"secret":              secret,
			"proxy-groups": []map[string]any{
				{"type": "select", "name": "Biu", "proxies": []string{"DIRECT"}},
			},
			"rules": []string{"MATCH,Biu"},
		}
		data, err := json.Marshal(config)
		if err != nil {
			t.Fatal(err)
		}
		file := filepath.Join(home, "config.json")
		if err := os.WriteFile(file, data, 0600); err != nil {
			t.Fatal(err)
		}
		if code := startEngine(home, file, -1); code != 0 {
			t.Fatalf("startEngine returned %d", code)
		}
		if code := startEngine(home, file, -1); code != 1 {
			t.Fatalf("second start returned %d", code)
		}

		request, err := http.NewRequest("GET", "http://"+address+"/proxies/Biu", nil)
		if err != nil {
			t.Fatal(err)
		}
		if status := requestStatus(t, request); status != http.StatusUnauthorized {
			t.Fatalf("unauthenticated controller returned %d", status)
		}
		request.Header.Set("Authorization", "Bearer "+secret)
		if status := requestStatus(t, request); status != http.StatusOK {
			t.Fatalf("selector returned %d", status)
		}
		stopEngine()
		if conn, err := net.Dial("tcp", address); err == nil {
			_ = conn.Close()
			t.Fatal("controller still accepts connections after stop")
		}
	}
}

func requestStatus(t *testing.T, request *http.Request) int {
	t.Helper()
	client := &http.Client{Transport: &http.Transport{DisableKeepAlives: true}}
	response, err := client.Do(request)
	if err != nil {
		t.Fatal(err)
	}
	_ = response.Body.Close()
	return response.StatusCode
}
