package main

import (
	"io"
	"log"
	"net"
	"path/filepath"
	"testing"
	"time"

	"performancemonitor-go/internal/config"
	"performancemonitor-go/internal/control"
)

func freePort(t *testing.T) int {

	t.Helper()

	listener, err := net.Listen("tcp", "127.0.0.1:0")

	if err != nil {

		t.Fatalf("reserve port: %v", err)
	}

	port := listener.Addr().(*net.TCPAddr).Port

	listener.Close()
	return port
}

func newTestSupervisor(t *testing.T, port int) *supervisor {

	t.Helper()

	cfg := config.Config{
		Port: port,
		Path: filepath.Join(t.TempDir(), "config.json"),
	}

	return &supervisor{
		logger:  log.New(io.Discard, "", 0),
		cfg:     cfg,
		started: time.Now(),
	}
}

func TestReloadWhileOffOnlyPersists(t *testing.T) {

	supervisor := newTestSupervisor(t, freePort(t))
	newPort := freePort(t)

	err := supervisor.Reload(control.ConfigPayload{
		Port: newPort,
	})

	if err != nil {

		t.Fatalf("reload while off: %v", err)
	}

	if supervisor.engine != nil {

		t.Fatalf("reload while off started an engine; monitoring must stay off")
	}

	if supervisor.cfg.Port != newPort {

		t.Errorf("port = %d, want %d", supervisor.cfg.Port, newPort)
	}

	saved, err := config.Load(supervisor.cfg.Path)

	if err != nil {

		t.Fatalf("load saved config: %v", err)
	}

	if saved.Port != newPort {

		t.Errorf("saved port = %d, want %d", saved.Port, newPort)
	}
}

func TestReloadWhileRunningPreservesPaused(t *testing.T) {

	supervisor := newTestSupervisor(t, freePort(t))

	if err := supervisor.Start(); err != nil {

		t.Fatalf("start: %v", err)
	}

	defer supervisor.Stop()

	if err := supervisor.SetPaused(true); err != nil {

		t.Fatalf("pause: %v", err)
	}

	newPort := freePort(t)

	if err := supervisor.Reload(control.ConfigPayload{Port: newPort}); err != nil {

		t.Fatalf("reload while running: %v", err)
	}

	if supervisor.engine == nil {

		t.Fatalf("engine missing after reload")
	}

	if !supervisor.engine.Paused() {

		t.Errorf("paused state lost across reload")
	}

	if supervisor.cfg.Port != newPort {

		t.Errorf("port = %d, want %d", supervisor.cfg.Port, newPort)
	}
}

func TestEngineCloseIsIdempotent(t *testing.T) {

	supervisor := newTestSupervisor(t, freePort(t))

	if err := supervisor.Start(); err != nil {

		t.Fatalf("start: %v", err)
	}

	engine := supervisor.engine

	engine.Close()
	engine.Close()
	supervisor.Stop()
}

func TestStartWithPortTakenLeavesEngineOff(t *testing.T) {

	occupant, err := net.Listen("tcp", "127.0.0.1:0")

	if err != nil {

		t.Fatalf("occupy port: %v", err)
	}

	defer occupant.Close()

	port := occupant.Addr().(*net.TCPAddr).Port
	supervisor := newTestSupervisor(t, port)

	if err := supervisor.Start(); err == nil {

		t.Fatalf("start on a taken port should error")
	}

	status := supervisor.Status()

	if status.Running {

		t.Errorf("status should report not running after a failed start")
	}

	if status.Port != port {

		t.Errorf("status port = %d, want %d", status.Port, port)
	}
}
