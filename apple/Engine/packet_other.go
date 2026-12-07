//go:build !darwin

package main

import (
	"errors"

	"github.com/metacubex/mihomo/listener/config"
	singtun "github.com/metacubex/mihomo/listener/sing_tun"
)

func attachTun(config.Tun, int) (*singtun.Listener, error) {
	return nil, errors.New("the packet tunnel requires Darwin")
}
