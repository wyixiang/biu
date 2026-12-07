//go:build darwin

package main

import (
	"github.com/metacubex/mihomo/listener/config"
	singtun "github.com/metacubex/mihomo/listener/sing_tun"
	"github.com/metacubex/mihomo/tunnel"
	"golang.org/x/sys/unix"
)

func attachTun(options config.Tun, borrowedFD int) (*singtun.Listener, error) {
	fd, err := unix.Dup(borrowedFD)
	if err != nil {
		return nil, err
	}
	unix.CloseOnExec(fd)
	var original unix.Stat_t
	if err := unix.Fstat(fd, &original); err != nil {
		_ = unix.Close(fd)
		return nil, err
	}
	options.FileDescriptor = fd
	listener, err := singtun.New(options, tunnel.Tunnel)
	if err != nil {
		// Once sing-tun creates the native interface, its error cleanup closes fd.
		// Close it here only when it still refers to our socket.
		var current unix.Stat_t
		if unix.Fstat(fd, &current) == nil && current.Dev == original.Dev &&
			current.Ino == original.Ino && current.Mode == original.Mode {
			_ = unix.Close(fd)
		}
	}
	return listener, err
}
