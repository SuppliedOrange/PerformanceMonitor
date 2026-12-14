// Package api serves the two local endpoints the wallpapers use.
//
// It answers from memory. Before v1.2.1 the Python service re-read its
// frame file per request, which raced the writer and produced intermittent
// HTTP 500s. v1.2.1 already serves from memory; it still writes the file and
// spawns nvidia-smi every tick, neither of which happens on this request path.
package api

import (
	"encoding/json"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync/atomic"
	"time"
)

// Server holds the latest frame and the facts needed by /status.
type Server struct {

	port     int
	body     atomic.Pointer[[]byte]
	gpuReady atomic.Bool
	paused   atomic.Bool

	requests    atomic.Int64
	lastRequest atomic.Int64
}

// New builds a server for one port.
//
// @param port Port the listener uses, reported by /status.
// @returns A server with no frame yet.
func New(port int) *Server {

	return &Server{port: port}
}

// SetBody replaces the frame served to clients. The slice must not be mutated
// after this call, because requests can read it at any time.
//
// @param body Complete JSON document for /performance.
func (s *Server) SetBody(body []byte) {

	s.body.Store(&body)
}

// SetGPUAvailable records whether the GPU collector opened, for /status.
//
// @param available True when NVML initialised.
func (s *Server) SetGPUAvailable(available bool) {

	s.gpuReady.Store(available)
}

// SetPaused records whether sampling is paused, for /status.
//
// @param paused True while the monitor is paused.
func (s *Server) SetPaused(paused bool) {

	s.paused.Store(paused)
}

// RequestStats reports how many frames have been served and how long ago the
// last one was.
//
// @returns Request count and the age in seconds, or -1 when none yet.
func (s *Server) RequestStats() (int64, float64) {

	return s.requests.Load(), s.lastRequestAge()
}

// lastRequestAge returns the seconds since the last served frame.
//
// @returns Age in seconds, or -1 when no request has arrived.
func (s *Server) lastRequestAge() float64 {

	last := s.lastRequest.Load()

	if last == 0 {

		return -1
	}

	return time.Since(time.Unix(0, last)).Seconds()
}

// statusReply is the /status document, kept in the same shape as the original.
type statusReply struct {

	Status               string  `json:"status"`
	Service              string  `json:"service"`
	Port                 int     `json:"port"`
	GPUAvailable         bool    `json:"gpu_available"`
	Paused               bool    `json:"paused"`
	Requests             int64   `json:"requests"`
	LastRequestSecondsAgo float64 `json:"last_request_seconds_ago"`
	Timestamp            float64 `json:"timestamp"`
}

// Handler returns the request handler.
//
// @returns A handler for /performance, /status and OPTIONS.
func (s *Server) Handler() http.HandlerFunc {

	return func(writer http.ResponseWriter, request *http.Request) {

		applyCORS(writer, request)

		// Browsers preflight cross origin reads, including from file:// pages
		// whose Origin is the literal "null". The original answered 204.

		if request.Method == http.MethodOptions {

			writer.WriteHeader(http.StatusNoContent)
			return
		}

		if request.Method != http.MethodGet {

			writeJSON(writer, http.StatusMethodNotAllowed, []byte(`{"error":"Method not allowed"}`))
			return
		}

		switch request.URL.Path {

		case "/performance":

			frame := s.body.Load()

			if frame == nil {

				writeJSON(writer, http.StatusServiceUnavailable, []byte(`{"error":"No frame yet"}`))
				return
			}

			// Request tracking is what lets the tray tell a first time user
			// whether their wallpaper is actually connected.

			s.requests.Add(1)
			s.lastRequest.Store(time.Now().UnixNano())

			writeJSON(writer, http.StatusOK, *frame)

		case "/status":

			body, err := json.Marshal(statusReply{
				Status:                "running",
				Service:               "Performance Monitor Service",
				Port:                  s.port,
				GPUAvailable:          s.gpuReady.Load(),
				Paused:                s.paused.Load(),
				Requests:              s.requests.Load(),
				LastRequestSecondsAgo: s.lastRequestAge(),
				Timestamp:             float64(time.Now().UnixNano()) / 1e9,
			})

			if err != nil {

				writeJSON(writer, http.StatusInternalServerError, []byte(`{"error":"Encode failed"}`))
				return
			}

			writeJSON(writer, http.StatusOK, body)

		default:

			writeJSON(writer, http.StatusNotFound, []byte(`{"error":"Not found"}`))
		}
	}
}

// applyCORS reproduces the original header rules, with one deliberate
// tightening: the origin host must be exactly loopback (see isLoopbackOrigin).
//
// A request without Origin gets *, an opaque "null" origin is echoed as null,
// and localhost pages are echoed back with Vary so a cache cannot mix them.
// Any other origin gets no allow header, so the browser blocks the read.
//
// @param writer Response writer.
// @param request Incoming request.
func applyCORS(writer http.ResponseWriter, request *http.Request) {

	origin := request.Header.Get("Origin")

	switch {

	case origin == "":

		writer.Header().Set("Access-Control-Allow-Origin", "*")

	case origin == "null":

		writer.Header().Set("Access-Control-Allow-Origin", "null")

	case isLoopbackOrigin(origin):

		writer.Header().Set("Access-Control-Allow-Origin", origin)
		writer.Header().Add("Vary", "Origin")
	}

	writer.Header().Set("Access-Control-Allow-Methods", "GET, OPTIONS")
	writer.Header().Set("Access-Control-Allow-Headers", "Content-Type")
}

// isLoopbackOrigin reports whether an Origin header names a loopback HTTP
// origin, judged by parsed host rather than prefix, so that
// http://127.0.0.1.evil.example and http://127.0.0.1@evil.example do not
// qualify the way the original prefix match allowed.
//
// @param origin Origin header value.
// @returns True for http://127.0.0.1 or http://localhost, with any port.
func isLoopbackOrigin(origin string) bool {

	parsed, err := url.Parse(origin)

	if err != nil || parsed.Scheme != "http" {

		return false
	}

	host := strings.ToLower(parsed.Hostname())

	return host == "127.0.0.1" || host == "localhost"
}

// writeJSON writes a complete body with the original headers.
//
// @param writer Response writer.
// @param status HTTP status code.
// @param body JSON document.
func writeJSON(writer http.ResponseWriter, status int, body []byte) {

	writer.Header().Set("Content-Type", "application/json; charset=utf-8")
	writer.Header().Set("Cache-Control", "no-store")
	writer.Header().Set("Content-Length", strconv.Itoa(len(body)))
	writer.WriteHeader(status)

	_, _ = writer.Write(body)
}
