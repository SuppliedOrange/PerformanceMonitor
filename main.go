// Command PerformanceMonitor-Go is a drop in replacement for the Python
// PerformanceMonitor Windows service, with a local control channel for the tray.
//
// It serves the same JSON on the same port to the same Wallpaper Engine pages,
// but reads the counters directly instead of spawning nvidia-smi every second.
//
// Usage:
//
//	PerformanceMonitor-Go install       create the auto start service
//	PerformanceMonitor-Go remove        stop and delete the service
//	PerformanceMonitor-Go start         start the service
//	PerformanceMonitor-Go stop          stop the service
//	PerformanceMonitor-Go status        print the control channel status
//	PerformanceMonitor-Go pause         stop sampling, keep the last frame
//	PerformanceMonitor-Go resume        resume sampling
//	PerformanceMonitor-Go off           stop the sampler and the listener
//	PerformanceMonitor-Go on            start them again
//	PerformanceMonitor-Go -foreground   serve in the console
//	PerformanceMonitor-Go -probe        print one frame of JSON and exit
package main

import (
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"os"
	"os/signal"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"time"

	"golang.org/x/sys/windows/svc"
	"golang.org/x/sys/windows/svc/mgr"

	"performancemonitor-go/internal/api"
	"performancemonitor-go/internal/config"
	"performancemonitor-go/internal/control"
	"performancemonitor-go/internal/frame"
	"performancemonitor-go/internal/logfile"
	"performancemonitor-go/internal/sample"
	"performancemonitor-go/internal/version"
)

const (
	serviceName        = "PerformanceMonitor"
	serviceDisplayName = "Performance Monitor Service"
	serviceDescription = "System performance monitoring service for Wallpaper Engine"

	// logLimit caps the live log. One older generation is kept beside it, so a
	// paused or noisy service cannot repeat the old 10 MB unbounded log.
	logLimit = 2 * 1024 * 1024
)

// engine is the running sampler and HTTP server.
type engine struct {

	cfg        config.Config
	logger     *log.Logger
	sampler    *sample.Sampler
	server     *api.Server
	httpServer *http.Server
	stop       chan struct{}
	done       chan struct{}
	closeOnce  sync.Once

	frameWriteFailed bool

	paused      atomic.Bool
	hwinfoCount atomic.Int64
	sampleAvg   atomic.Int64
	sampleMax   atomic.Int64
}

// main dispatches the subcommands, then joins the service host or the console.
func main() {

	if len(os.Args) > 1 {

		switch strings.ToLower(os.Args[1]) {

		case "install":

			if err := installService(); err != nil {

				fmt.Fprintln(os.Stderr, "install failed:", err)
				os.Exit(1)
			}

			return

		case "remove":

			if err := removeService(); err != nil {

				fmt.Fprintln(os.Stderr, "remove failed:", err)
				os.Exit(1)
			}

			return

		case "start":

			if err := startService(); err != nil {

				fmt.Fprintln(os.Stderr, "start failed:", err)
				os.Exit(1)
			}

			return

		case "stop":

			if err := stopService(); err != nil {

				fmt.Fprintln(os.Stderr, "stop failed:", err)
				os.Exit(1)
			}

			return

		case "status", "pause", "resume", "on", "off":

			runControl(strings.ToLower(os.Args[1]))
			return

		case "reload":

			reloadFromFile()
			return
		}
	}

	// The service control manager starts the binary with no arguments. The only
	// reliable way to tell that apart from a curious user running it is to ask
	// the SCM.

	if runningAsService() {

		runService()
		return
	}

	runConsole()
}

// runControl sends one command over the pipe and prints the result.
//
// @param command Status, pause, resume, on or off.
func runControl(command string) {

	response, err := control.Call(control.Request{Command: command})

	if err != nil {

		fmt.Fprintln(os.Stderr, "control:", err)
		os.Exit(1)
	}

	if response.Status != nil {

		body, _ := json.MarshalIndent(response.Status, "", "  ")
		fmt.Println(string(body))
	}

	if !response.OK {

		fmt.Fprintln(os.Stderr, response.Error)
		os.Exit(1)
	}
}

// reloadFromFile re-applies config.json through the control channel. This is
// what the settings dialog does with edited values, and it is handy from a
// script after hand editing the file.
func reloadFromFile() {

	cfg, err := config.Load("")

	if err != nil {

		fmt.Fprintln(os.Stderr, "config:", err)
		os.Exit(1)
	}

	response, err := control.Call(control.Request{
		Command: "reload",
		Config: &control.ConfigPayload{
			Port:    cfg.Port,
			Psutil:  cfg.Collect.Psutil,
			Hwinfo:  cfg.Collect.Hwinfo,
			UserSID: cfg.UserSID,
		},
	})

	if err != nil {

		fmt.Fprintln(os.Stderr, "control:", err)
		os.Exit(1)
	}

	if response.Status != nil {

		body, _ := json.MarshalIndent(response.Status, "", "  ")
		fmt.Println(string(body))
	}

	if !response.OK {

		fmt.Fprintln(os.Stderr, response.Error)
		os.Exit(1)
	}
}

// runningAsService asks the SCM whether this process was started by it.
//
// @returns True when the process is a service.
func runningAsService() bool {

	isService, err := svc.IsWindowsService()

	if err != nil {

		return false
	}

	return isService
}

// runService runs the sampler under the service control manager.
func runService() {

	// The service has no console, so its log is the only record. A failure to
	// open the log must not stop the monitor from running.

	directory := config.Directory()

	_ = os.MkdirAll(directory, 0o755)

	writer, err := logfile.New(config.DefaultLogPath(), logLimit)

	if err != nil {

		_ = svc.Run(serviceName, &serviceHandler{logger: log.New(io.Discard, "", 0)})
		return
	}

	defer writer.Close()

	logger := log.New(writer, "", log.LstdFlags)

	if err := svc.Run(serviceName, &serviceHandler{logger: logger}); err != nil {

		logger.Printf("service host error: %v", err)
	}
}

// serviceHandler implements the service lifecycle around the supervisor.
type serviceHandler struct {

	logger *log.Logger
}

// Execute starts the monitor and the control channel, then waits for stop.
//
// @param arguments Service arguments, unused.
// @param requests Control requests from the SCM.
// @param status Status channel.
// @returns Whether the service needs a recovery action, and a Win32 error code.
func (h *serviceHandler) Execute(_ []string, requests <-chan svc.ChangeRequest, status chan<- svc.Status) (bool, uint32) {

	status <- svc.Status{State: svc.StartPending}

	cfg, err := config.Load("")

	if err != nil {

		h.logger.Printf("config error, using defaults: %v", err)
		// Degrade instead of exiting, so the control channel below still serves
		// and the tray can show the problem instead of a vanished service.
	}

	h.logger.Printf("%s starting (port %d)", version.Value, cfg.Port)

	supervisor := newSupervisor(cfg, h.logger)

	if err := supervisor.Start(); err != nil {

		h.logger.Printf("start error, monitoring off until fixed: %v", err)
		// Degrade instead of exiting, so the control channel below still serves
		// and the tray can show the problem instead of a vanished service.
	}

	go func() {

		if serveErr := control.Serve(supervisor.Handle); serveErr != nil {

			h.logger.Printf("control channel stopped: %v", serveErr)
		}
	}()

	status <- svc.Status{State: svc.Running, Accepts: svc.AcceptStop | svc.AcceptShutdown}

	for request := range requests {

		switch request.Cmd {

		case svc.Stop, svc.Shutdown:

			status <- svc.Status{State: svc.StopPending}
			supervisor.Stop()

			return false, 0
		}
	}

	supervisor.Stop()

	return false, 0
}

// supervisor owns the current engine and serialises control commands.
type supervisor struct {

	mutex   sync.Mutex
	logger  *log.Logger
	cfg     config.Config
	engine  *engine
	started time.Time
}

// newSupervisor builds a supervisor for one configuration.
//
// @param cfg Effective configuration.
// @param logger Destination for lifecycle lines.
// @returns A supervisor with no engine yet.
func newSupervisor(cfg config.Config, logger *log.Logger) *supervisor {

	return &supervisor{
		logger:  logger,
		cfg:     cfg,
		started: time.Now(),
	}
}

// Start brings the engine up.
//
// @returns An error when the port cannot be bound.
func (s *supervisor) Start() error {

	s.mutex.Lock()
	defer s.mutex.Unlock()

	return s.startLocked()
}

// startLocked starts an engine using the current configuration.
//
// @returns An error when the port cannot be bound.
func (s *supervisor) startLocked() error {

	instance, err := startEngine(s.cfg, s.logger)

	if err != nil {

		return err
	}

	s.engine = instance

	return nil
}

// Stop closes the engine, leaving no listener behind.
func (s *supervisor) Stop() {

	s.mutex.Lock()
	defer s.mutex.Unlock()

	if s.engine != nil {

		s.engine.Close()
		s.engine = nil
	}
}

// SetPaused pauses or resumes sampling without closing the listener.
//
// @param paused True to freeze the frame.
// @returns An error when the monitor is off.
func (s *supervisor) SetPaused(paused bool) error {

	s.mutex.Lock()
	defer s.mutex.Unlock()

	if s.engine == nil {

		return errors.New("monitoring is off")
	}

	s.engine.SetPaused(paused)

	return nil
}

// SetOn starts or stops the sampler and the listener.
//
// @param on True to start monitoring, false to stop it.
// @returns An error when starting fails.
func (s *supervisor) SetOn(on bool) error {

	s.mutex.Lock()
	defer s.mutex.Unlock()

	if on {

		if s.engine != nil {

			return nil
		}

		return s.startLocked()
	}

	if s.engine != nil {

		s.engine.Close()
		s.engine = nil
	}

	return nil
}

// Reload applies new settings, keeping the old configuration on any failure.
//
// @param payload New port and collector flags from the tray.
// @returns An error when the new port cannot be bound or the file cannot be written.
func (s *supervisor) Reload(payload control.ConfigPayload) error {

	s.mutex.Lock()
	defer s.mutex.Unlock()

	if payload.Port < 1 || payload.Port > 65535 {

		return fmt.Errorf("port %d is out of range", payload.Port)
	}

	previous := s.cfg

	updated := s.cfg
	updated.Port = payload.Port
	updated.Collect.Psutil = payload.Psutil
	updated.Collect.Hwinfo = payload.Hwinfo
	updated.UserSID = payload.UserSID

	wasRunning := s.engine != nil
	wasPaused := wasRunning && s.engine.Paused()

	// When monitoring is off, reload only persists the settings. Starting an
	// engine here would silently turn monitoring back on whenever the tray
	// saves anything at all.

	if !wasRunning {

		if err := config.Save(updated); err != nil {

			return fmt.Errorf("save settings: %w", err)
		}

		s.cfg = updated

		return nil
	}

	// A port change cannot be applied beside the old listener, so the engine is
	// closed first. If anything fails the old configuration is brought back.

	if s.engine != nil {

		s.engine.Close()
		s.engine = nil
	}

	instance, err := startEngine(updated, s.logger)

	if err != nil {

		s.logger.Printf("reload failed, restoring previous settings: %v", err)
		s.cfg = previous
		if restartErr := s.startLocked(); restartErr != nil {

			s.logger.Printf("restart with previous settings also failed: %v", restartErr)
		}

		return err
	}

	if wasPaused {

		instance.SetPaused(true)
	}

	if err := config.Save(updated); err != nil {

		instance.Close()
		s.cfg = previous
		if restartErr := s.startLocked(); restartErr != nil {

			s.logger.Printf("restart with previous settings also failed: %v", restartErr)
		}

		return fmt.Errorf("save settings: %w", err)
	}

	s.cfg = updated
	s.engine = instance

	return nil
}

// Status reports the current state for the tray and the CLI.
//
// @returns A snapshot that is safe to serialise.
func (s *supervisor) Status() control.Status {

	s.mutex.Lock()
	defer s.mutex.Unlock()

	status := control.Status{
		Running:       s.engine != nil,
		Port:          s.cfg.Port,
		CollectPsutil: s.cfg.Collect.Psutil,
		CollectHwinfo: s.cfg.Collect.Hwinfo,
		UserSID:       s.cfg.UserSID,
		UptimeSeconds: time.Since(s.started).Seconds(),
		Version:       version.Value,
	}

	if s.engine != nil {

		status.Paused = s.engine.Paused()
		status.GPU = s.engine.GPUAvailable()
		status.GPUBackend = s.engine.GPUBackend()
		status.HwinfoSensors = int(s.engine.HwinfoCount())
		status.SampleAvgMicros = s.engine.SampleAverageMicros()
		status.SampleMaxMicros = s.engine.SampleMaximumMicros()
		status.Requests, status.LastRequestSecondsAgo = s.engine.RequestStats()
	}

	return status
}

// Handle answers one control request.
//
// @param request Command from the tray or the CLI.
// @returns The response to send back.
func (s *supervisor) Handle(request control.Request) control.Response {

	command := strings.ToLower(strings.TrimSpace(request.Command))

	switch command {

	case "status":

		status := s.Status()
		return control.Response{OK: true, Status: &status}

	case "pause", "resume":

		if err := s.SetPaused(command == "pause"); err != nil {

			return control.Response{Error: err.Error()}
		}

	case "on", "off":

		if err := s.SetOn(command == "on"); err != nil {

			return control.Response{Error: err.Error()}
		}

	case "reload":

		if request.Config == nil {

			return control.Response{Error: "reload needs a config payload"}
		}

		if err := s.Reload(*request.Config); err != nil {

			return control.Response{Error: err.Error()}
		}

	default:

		return control.Response{Error: "unknown command: " + request.Command}
	}

	status := s.Status()

	return control.Response{OK: true, Status: &status}
}

// startEngine wires the sampler, the frame holder and the listener.
//
// @param cfg Effective configuration.
// @param logger Destination for lifecycle lines.
// @returns A running engine, or an error when the port is taken.
func startEngine(cfg config.Config, logger *log.Logger) (*engine, error) {

	sampler := sample.New(cfg.Collect, cfg.UserSID, logger.Printf)

	server := api.New(cfg.Port)
	server.SetGPUAvailable(sampler.GPUAvailable())

	// Produce one frame before the listener opens, so the first request always
	// gets a valid document. The counters are primed here, which means the very
	// first frame reports zero usage and the second one is live.

	payload := sampler.Next()

	body, err := json.Marshal(payload)

	if err != nil {

		sampler.Close()
		return nil, fmt.Errorf("encode first frame: %w", err)
	}

	server.SetBody(body)

	listener, err := net.Listen("tcp", fmt.Sprintf("127.0.0.1:%d", cfg.Port))

	if err != nil {

		sampler.Close()
		return nil, fmt.Errorf("listen on port %d: %w", cfg.Port, err)
	}

	instance := &engine{
		cfg:     cfg,
		logger:  logger,
		sampler: sampler,
		server:  server,
		stop:    make(chan struct{}),
		done:    make(chan struct{}),
	}

	instance.httpServer = &http.Server{
		Handler:           server.Handler(),
		ReadHeaderTimeout: 5 * time.Second,
	}

	go func() {

		// A closed listener during shutdown returns ErrServerClosed; anything
		// else is worth a log line.

		if serveErr := instance.httpServer.Serve(listener); serveErr != nil && serveErr != http.ErrServerClosed {

			logger.Printf("http server stopped: %v", serveErr)
		}
	}()

	writeFrameFile(cfg, body, &instance.frameWriteFailed, logger)

	go instance.loop()

	logger.Printf(
		"serving http://127.0.0.1:%d/performance (psutil=%t hwinfo=%t gpu=%t config=%s)",
		cfg.Port,
		cfg.Collect.Psutil,
		cfg.Collect.Hwinfo,
		sampler.GPUAvailable(),
		cfg.Path,
	)

	return instance, nil
}

// loop samples once per second and swaps the served frame.
func (e *engine) loop() {

	ticker := time.NewTicker(time.Second)

	defer ticker.Stop()
	defer close(e.done)

	var total time.Duration
	var maximum time.Duration
	var count int

	for {

		select {

		case <-e.stop:

			return

		case <-ticker.C:

			// A paused monitor keeps serving the last frame and does no work.

			if e.paused.Load() {

				continue
			}

			start := time.Now()

			payload := e.sampler.Next()

			body, err := json.Marshal(payload)

			if err == nil {

				e.server.SetBody(body)

				writeFrameFile(e.cfg, body, &e.frameWriteFailed, e.logger)
			}

			if sensors, ok := payload.Hwinfo.([]frame.Sensor); ok {

				e.hwinfoCount.Store(int64(len(sensors)))
			}

			cost := time.Since(start)

			total += cost

			if cost > maximum {

				maximum = cost
			}

			count++

			// One line a minute proves the cost, the same way pulse does.

			if count == 60 {

				e.sampleAvg.Store(total.Microseconds() / int64(count))
				e.sampleMax.Store(maximum.Microseconds())

				e.logger.Printf(
					"cost: sample avg %dus max %dus",
					total.Microseconds()/int64(count),
					maximum.Microseconds(),
				)

				total = 0
				maximum = 0
				count = 0
			}
		}
	}
}

// Close stops sampling and the listener, then waits for the loop to exit.
func (e *engine) Close() {

	e.closeOnce.Do(func() {

		close(e.stop)

		_ = e.httpServer.Close()

		// Wait for the sampling loop to leave Next() before closing the
		// sampler, so GPU libraries are never shut down mid-reading. The
		// sampler mutex is the second line of defence for stray callers.

		<-e.done

		e.sampler.Close()
	})
}

// writeFrameFile rewrites performance.json beside config.json, as the Python
// service did every tick, for anything that reads the file instead of HTTP.
// The write is temp-plus-rename so a reader never sees a torn document, and
// a failure is logged once rather than every second.
//
// @param cfg Effective configuration, for the data directory.
// @param body Complete JSON document for this tick.
// @param alreadyFailed Set on the first failure, to log only once.
// @param logger Destination for the one failure line.
func writeFrameFile(cfg config.Config, body []byte, alreadyFailed *bool, logger *log.Logger) {

	directory := filepath.Dir(cfg.Path)

	target := filepath.Join(directory, "performance.json")

	temporary := target + ".tmp"

	fail := func(err error) {

		if !*alreadyFailed {

			*alreadyFailed = true
			logger.Printf("write performance.json: %v", err)
		}
	}

	if err := os.MkdirAll(directory, 0o755); err != nil {

		fail(err)
		return
	}

	if err := os.WriteFile(temporary, body, 0o644); err != nil {

		fail(err)
		return
	}

	if err := os.Rename(temporary, target); err != nil {

		_ = os.Remove(temporary)
		fail(err)
	}
}

// SetPaused freezes or resumes sampling and reports it on /status.
//
// @param paused True to stop sampling.
func (e *engine) SetPaused(paused bool) {

	e.paused.Store(paused)
	e.server.SetPaused(paused)

	if paused {

		e.logger.Printf("sampling paused")
		return
	}

	e.logger.Printf("sampling resumed")
}

// Paused reports the sampling state.
//
// @returns True while paused.
func (e *engine) Paused() bool {

	return e.paused.Load()
}

// GPUAvailable reports whether a GPU backend opened.
//
// @returns True when GPU values are live.
func (e *engine) GPUAvailable() bool {

	return e.sampler.GPUAvailable()
}

// GPUBackend names the GPU reader in use.
//
// @returns "nvml", "wddm" or "none".
func (e *engine) GPUBackend() string {

	return e.sampler.GPUBackend()
}

// RequestStats reports how many frames have been served and how long ago.
//
// @returns Request count and the age in seconds, or -1 when none yet.
func (e *engine) RequestStats() (int64, float64) {

	return e.server.RequestStats()
}

// HwinfoCount returns the number of sensors in the last frame.
//
// @returns Sensor count, zero when none are published.
func (e *engine) HwinfoCount() int64 {

	return e.hwinfoCount.Load()
}

// SampleAverageMicros returns the mean sample cost of the last minute.
//
// @returns Microseconds.
func (e *engine) SampleAverageMicros() int64 {

	return e.sampleAvg.Load()
}

// SampleMaximumMicros returns the worst sample cost of the last minute.
//
// @returns Microseconds.
func (e *engine) SampleMaximumMicros() int64 {

	return e.sampleMax.Load()
}

// runConsole handles -foreground and -probe.
func runConsole() {

	flags := flag.NewFlagSet(serviceName, flag.ExitOnError)

	foreground := flags.Bool("foreground", false, "serve in this console instead of as a service")
	probe := flags.Bool("probe", false, "print one frame of JSON and exit")
	port := flags.Int("port", 0, "override the port from config.json")
	configPath := flags.String("config", "", "override the config.json path")

	flags.Usage = func() {

		fmt.Fprintf(flags.Output(), "Usage: %s [install|remove|start|stop|status|pause|resume|on|off|reload] [-foreground] [-probe]\n", os.Args[0])
		flags.PrintDefaults()
	}

	_ = flags.Parse(os.Args[1:])

	if !*foreground && !*probe {

		flags.Usage()
		return
	}

	cfg, err := config.Load(*configPath)

	if err != nil {

		// Match the service: a malformed file degrades to defaults with a
		// warning instead of refusing to run at all.

		fmt.Fprintln(os.Stderr, "config warning, using defaults:", err)
	}

	if *port != 0 {

		cfg.Port = *port
	}

	if *probe {

		runProbe(cfg)
		return
	}

	logger := log.New(os.Stdout, "", log.LstdFlags)

	instance, err := startEngine(cfg, logger)

	if err != nil {

		fmt.Fprintln(os.Stderr, "start:", err)
		os.Exit(1)
	}

	signals := make(chan os.Signal, 1)

	signal.Notify(signals, os.Interrupt, syscall.SIGTERM)

	<-signals

	instance.Close()
}

// runProbe prints one live frame after a one second baseline.
//
// @param cfg Effective configuration.
func runProbe(cfg config.Config) {

	sampler := sample.New(cfg.Collect, cfg.UserSID, nil)

	defer sampler.Close()

	// The first frame only primes the counters, so it would report zero CPU and
	// zero network. Wait one tick to print real numbers.

	sampler.Next()

	time.Sleep(time.Second)

	payload := sampler.Next()

	body, err := json.MarshalIndent(payload, "", "  ")

	if err != nil {

		fmt.Fprintln(os.Stderr, "encode:", err)
		os.Exit(1)
	}

	fmt.Println(string(body))
}

// installService replaces any existing service of the same name with this
// binary, then starts it. This is what upgrades the Python install in place.
//
// @returns An error when the service manager refuses.
func installService() error {

	executable, err := os.Executable()

	if err != nil {

		return err
	}

	manager, err := mgr.Connect()

	if err != nil {

		return fmt.Errorf("connect to the service manager, run elevated: %w", err)
	}

	defer manager.Disconnect()

	// The Python service owns the name. Stop it and wait for deletion, because a
	// service that is still closing cannot be recreated.

	if existing, openErr := manager.OpenService(serviceName); openErr == nil {

		fmt.Println("existing service found, stopping it")

		_, _ = existing.Control(svc.Stop)
		waitForState(existing, svc.Stopped, 20*time.Second)

		if deleteErr := existing.Delete(); deleteErr != nil {

			existing.Close()
			return fmt.Errorf("delete existing service: %w", deleteErr)
		}

		existing.Close()

		if waitErr := waitForDeletion(manager, 30*time.Second); waitErr != nil {

			return waitErr
		}
	}

	service, err := manager.CreateService(serviceName, executable, mgr.Config{
		DisplayName:  serviceDisplayName,
		Description:  serviceDescription,
		StartType:    mgr.StartAutomatic,
		ErrorControl: mgr.ErrorNormal,
	})

	if err != nil {

		return fmt.Errorf("create service: %w", err)
	}

	defer service.Close()

	// Restart on failure, so a crash does not leave monitoring dead until
	// someone notices. A refusal here is a warning, not a failed install.

	if err := service.SetRecoveryActions([]mgr.RecoveryAction{

		{Type: mgr.ServiceRestart, Delay: time.Minute},
		{Type: mgr.ServiceRestart, Delay: time.Minute},
		{Type: mgr.ServiceRestart, Delay: time.Minute},
	}, 86400); err != nil {

		fmt.Println("warning: could not set service recovery actions:", err)
	}

	if err := service.Start(); err != nil {

		return fmt.Errorf("start service: %w", err)
	}

	fmt.Printf("service %q installed and started from %s\n", serviceName, executable)

	return nil
}

// removeService stops and deletes the service.
//
// @returns An error when the manager refuses.
func removeService() error {

	manager, err := mgr.Connect()

	if err != nil {

		return fmt.Errorf("connect to the service manager, run elevated: %w", err)
	}

	defer manager.Disconnect()

	service, err := manager.OpenService(serviceName)

	if err != nil {

		fmt.Println("service is not installed")
		return nil
	}

	defer service.Close()

	_, _ = service.Control(svc.Stop)
	waitForState(service, svc.Stopped, 20*time.Second)

	if err := service.Delete(); err != nil {

		return fmt.Errorf("delete service: %w", err)
	}

	fmt.Printf("service %q removed\n", serviceName)

	return nil
}

// startService starts an installed service.
//
// @returns An error when the service does not exist or refuses to start.
func startService() error {

	manager, err := mgr.Connect()

	if err != nil {

		return fmt.Errorf("connect to the service manager, run elevated: %w", err)
	}

	defer manager.Disconnect()

	service, err := manager.OpenService(serviceName)

	if err != nil {

		return fmt.Errorf("open service: %w", err)
	}

	defer service.Close()

	if err := service.Start(); err != nil {

		return fmt.Errorf("start service: %w", err)
	}

	fmt.Printf("service %q started\n", serviceName)

	return nil
}

// stopService stops an installed service and waits for it to settle.
//
// @returns An error when the service does not exist.
func stopService() error {

	manager, err := mgr.Connect()

	if err != nil {

		return fmt.Errorf("connect to the service manager, run elevated: %w", err)
	}

	defer manager.Disconnect()

	service, err := manager.OpenService(serviceName)

	if err != nil {

		return fmt.Errorf("open service: %w", err)
	}

	defer service.Close()

	if _, err := service.Control(svc.Stop); err != nil {

		return fmt.Errorf("stop service: %w", err)
	}

	waitForState(service, svc.Stopped, 20*time.Second)

	fmt.Printf("service %q stopped\n", serviceName)

	return nil
}

// waitForState polls until the service reaches a state or the timeout passes.
//
// @param service Open service handle.
// @param target State to wait for.
// @param timeout Maximum wait.
func waitForState(service *mgr.Service, target svc.State, timeout time.Duration) {

	deadline := time.Now().Add(timeout)

	for time.Now().Before(deadline) {

		current, err := service.Query()

		if err != nil {

			return
		}

		if current.State == target {

			return
		}

		time.Sleep(250 * time.Millisecond)
	}
}

// waitForDeletion polls until the service name disappears.
//
// @param manager Connected service manager.
// @param timeout Maximum wait.
// @returns An error when the name is still present at the deadline.
func waitForDeletion(manager *mgr.Mgr, timeout time.Duration) error {

	deadline := time.Now().Add(timeout)

	for time.Now().Before(deadline) {

		service, err := manager.OpenService(serviceName)

		if err != nil {

			return nil
		}

		service.Close()

		time.Sleep(500 * time.Millisecond)
	}

	return fmt.Errorf("service %q is still marked for deletion", serviceName)
}
