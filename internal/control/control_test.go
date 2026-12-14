//go:build windows

package control

import (
	"fmt"
	"os"
	"sync"
	"testing"
	"time"
)

func callWithRetry(t *testing.T, pipeName string, request Request) Response {

	t.Helper()

	var lastErr error

	for attempt := 0; attempt < 50; attempt++ {

		response, err := CallOnPipe(pipeName, request)

		if err == nil {

			return response
		}

		lastErr = err
		time.Sleep(100 * time.Millisecond)
	}

	t.Fatalf("call never succeeded: %v", lastErr)
	return Response{}
}

func TestServeAndCallConcurrent(t *testing.T) {

	pipeName := fmt.Sprintf(`\\.\pipe\PerformanceMonitorControlTest%d`, os.Getpid())

	go func() {

		_ = ServeOnPipe(pipeName, func(request Request) Response {

			return Response{
				OK:     true,
				Status: &Status{Version: request.Command},
			}
		})
	}()

	commands := []string{"status", "pause", "resume", "on"}

	var waitGroup sync.WaitGroup

	failures := make(chan error, len(commands))

	for _, command := range commands {

		waitGroup.Add(1)

		go func(command string) {

			defer waitGroup.Done()

			response := callWithRetry(t, pipeName, Request{Command: command})

			if !response.OK || response.Status == nil || response.Status.Version != command {

				failures <- fmt.Errorf("command %q: unexpected response %+v", command, response)
			}
		}(command)
	}

	waitGroup.Wait()
	close(failures)

	for failure := range failures {

		t.Error(failure)
	}
}
