//go:build windows

// Package control is the local control channel between the service and the
// tray.
//
// It is a named pipe rather than an HTTP endpoint on purpose. The HTTP listener
// on port 5000 is reachable by any wallpaper page, so it stays read only. A
// pipe connection is subject to the named pipe ACL: SYSTEM, Administrators and
// interactive users only.
package control

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"unsafe"

	"golang.org/x/sys/windows"
)

// PipeName is the fixed pipe both sides connect to.
const PipeName = `\\.\pipe\PerformanceMonitorControl`

// maxMessage bounds one request or response.
const maxMessage = 64 * 1024

// pipeSDDL grants full access to SYSTEM, Administrators and interactive users.
// Network and batch logons cannot reach it.
const pipeSDDL = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;IU)"

// ConfigPayload is the settings the tray asks the service to apply.
type ConfigPayload struct {

	Port    int    `json:"port"`
	Psutil  bool   `json:"psutil"`
	Hwinfo  bool   `json:"hwinfo"`
	UserSID string `json:"user_sid"`
}

// Request is one command.
type Request struct {

	Command string         `json:"command"`
	Config  *ConfigPayload `json:"config,omitempty"`
}

// Status is the service state the tray renders.
type Status struct {

	Running         bool    `json:"running"`
	Paused          bool    `json:"paused"`
	Port            int     `json:"port"`
	GPU             bool    `json:"gpu"`
	HwinfoSensors   int     `json:"hwinfo_sensors"`
	CollectPsutil   bool    `json:"collect_psutil"`
	CollectHwinfo   bool    `json:"collect_hwinfo"`
	UserSID         string  `json:"user_sid"`
	UptimeSeconds   float64 `json:"uptime_seconds"`
	SampleAvgMicros int64   `json:"sample_avg_us"`
	SampleMaxMicros int64   `json:"sample_max_us"`
	GPUBackend      string  `json:"gpu_backend"`
	Requests        int64   `json:"requests"`
	LastRequestSecondsAgo float64 `json:"last_request_seconds_ago"`
	Version         string  `json:"version"`
}

// Response is the reply to one command.
type Response struct {

	OK     bool    `json:"ok"`
	Error  string  `json:"error,omitempty"`
	Status *Status `json:"status,omitempty"`
}

// Serve accepts control connections until it fails.
//
// @param handler Called once per request.
// @returns The error that ended the loop, normally only on shutdown.
func Serve(handler func(Request) Response) error {

	return ServeOnPipe(PipeName, handler)
}

// ServeOnPipe is Serve on an explicit pipe name, for tests that cannot use
// the fixed production name while the real service is running.
//
// @param pipeName Full pipe path, for example \\.\pipe\Example.
// @param handler Called once per request.
func ServeOnPipe(pipeName string, handler func(Request) Response) error {

	descriptor, err := windows.SecurityDescriptorFromString(pipeSDDL)

	if err != nil {

		return fmt.Errorf("control descriptor: %w", err)
	}

	attributes := &windows.SecurityAttributes{
		Length:             uint32(unsafe.Sizeof(windows.SecurityAttributes{})),
		SecurityDescriptor: descriptor,
	}

	for {

		name, err := windows.UTF16PtrFromString(pipeName)

		if err != nil {

			return err
		}

		handle, err := windows.CreateNamedPipe(
			name,
			windows.PIPE_ACCESS_DUPLEX,
			windows.PIPE_TYPE_BYTE|windows.PIPE_READMODE_BYTE|windows.PIPE_WAIT,
			windows.PIPE_UNLIMITED_INSTANCES,
			4096,
			4096,
			0,
			attributes,
		)

		if err != nil {

			return fmt.Errorf("create control pipe: %w", err)
		}

		connectErr := windows.ConnectNamedPipe(handle, nil)

		// ERROR_PIPE_CONNECTED means a client connected before ConnectNamedPipe
		// was called, which is a success, not a failure.

		if connectErr != nil && connectErr != windows.ERROR_PIPE_CONNECTED {

			windows.CloseHandle(handle)
			continue
		}

		// Each connection is handled on its own goroutine, so one silent or
		// slow client cannot starve every other caller behind the accept
		// loop. The handler serialises itself where it must.

		go func(connected windows.Handle) {

			defer windows.DisconnectNamedPipe(connected)
			defer windows.CloseHandle(connected)

			serveConnection(connected, handler)
		}(handle)
	}
}

// serveConnection reads one request, answers it, and returns.
//
// @param handle Connected pipe handle.
// @param handler Request handler.
func serveConnection(handle windows.Handle, handler func(Request) Response) {

	request, err := readMessage(handle)

	if err != nil {

		return
	}

	response := handler(request)

	_ = writeMessage(handle, response)
}

// readMessage reads up to one newline terminated JSON document.
//
// @param handle Pipe handle.
// @returns The decoded request.
func readMessage(handle windows.Handle) (Request, error) {

	var request Request

	collected := make([]byte, 0, 4096)
	chunk := make([]byte, 4096)

	for len(collected) < maxMessage {

		var read uint32

		if err := windows.ReadFile(handle, chunk, &read, nil); err != nil {

			return request, err
		}

		if read == 0 {

			break
		}

		collected = append(collected, chunk[:read]...)

		if bytes.IndexByte(collected, '\n') >= 0 {

			break
		}
	}

	line := bytes.TrimSpace(collected)

	if len(line) == 0 {

		return request, errors.New("empty control request")
	}

	err := json.Unmarshal(line, &request)

	return request, err
}

// writeMessage encodes and writes one response.
//
// @param handle Pipe handle.
// @param response Response to send.
// @returns Any write error.
func writeMessage(handle windows.Handle, response Response) error {

	data, err := json.Marshal(response)

	if err != nil {

		return err
	}

	data = append(data, '\n')

	var written uint32

	if err := windows.WriteFile(handle, data, &written, nil); err != nil {

		return err
	}

	return windows.FlushFileBuffers(handle)
}

// Call sends one command and returns the reply.
//
// @param request Command to send.
// @returns The service response.
func Call(request Request) (Response, error) {

	return CallOnPipe(PipeName, request)
}

// CallOnPipe is Call on an explicit pipe name, for tests.
//
// @param pipeName Full pipe path, for example \\.\pipe\Example.
// @param request Command to send.
// @returns The service response.
func CallOnPipe(pipeName string, request Request) (Response, error) {

	var response Response

	name, err := windows.UTF16PtrFromString(pipeName)

	if err != nil {

		return response, err
	}

	handle, err := windows.CreateFile(
		name,
		windows.GENERIC_READ|windows.GENERIC_WRITE,
		0,
		nil,
		windows.OPEN_EXISTING,
		0,
		0,
	)

	if err != nil {

		return response, err
	}

	defer windows.CloseHandle(handle)

	data, err := json.Marshal(request)

	if err != nil {

		return response, err
	}

	data = append(data, '\n')

	var written uint32

	if err := windows.WriteFile(handle, data, &written, nil); err != nil {

		return response, err
	}

	if err := windows.FlushFileBuffers(handle); err != nil {

		return response, err
	}

	collected := make([]byte, 0, 4096)
	chunk := make([]byte, 4096)

	for len(collected) < maxMessage {

		var read uint32

		if err := windows.ReadFile(handle, chunk, &read, nil); err != nil {

			return response, err
		}

		if read == 0 {

			break
		}

		collected = append(collected, chunk[:read]...)

		if bytes.IndexByte(collected, '\n') >= 0 {

			break
		}
	}

	line := bytes.TrimSpace(collected)

	if len(line) == 0 {

		return response, errors.New("empty control reply")
	}

	err = json.Unmarshal(line, &response)

	return response, err
}
