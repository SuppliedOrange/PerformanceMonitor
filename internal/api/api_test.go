package api

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"testing"
)

func newTestServer() *Server {

	server := New(5000)
	server.SetBody([]byte(`{"ok":true}`))
	return server
}

func doRequest(server *Server, method string, target string, origin string) *httptest.ResponseRecorder {

	request := httptest.NewRequest(method, target, nil)

	if origin != "" {

		request.Header.Set("Origin", origin)
	}

	recorder := httptest.NewRecorder()
	server.Handler().ServeHTTP(recorder, request)
	return recorder
}

func TestCORSMatrix(t *testing.T) {

	cases := []struct {
		origin string
		want   string
		vary   bool
	}{
		{"", "*", false},
		{"null", "null", false},
		{"http://127.0.0.1:5000", "http://127.0.0.1:5000", true},
		{"http://localhost:8080", "http://localhost:8080", true},
		{"https://localhost:8080", "", false},
		{"http://127.0.0.1.evil.example", "", false},
		{"http://localhost.evil.example", "", false},
		{"http://127.0.0.1@evil.example", "", false},
		{"https://example.com", "", false},
	}

	server := newTestServer()

	for _, testCase := range cases {

		recorder := doRequest(server, http.MethodGet, "/performance", testCase.origin)

		if recorder.Code != http.StatusOK {

			t.Errorf("origin %q: status = %d, want 200", testCase.origin, recorder.Code)
		}

		got := recorder.Header().Get("Access-Control-Allow-Origin")

		if got != testCase.want {

			t.Errorf("origin %q: allow-origin = %q, want %q", testCase.origin, got, testCase.want)
		}

		vary := recorder.Header().Get("Vary") == "Origin"

		if vary != testCase.vary {

			t.Errorf("origin %q: vary = %v, want %v", testCase.origin, vary, testCase.vary)
		}
	}
}

func TestOptionsPreflight(t *testing.T) {

	recorder := doRequest(newTestServer(), http.MethodOptions, "/performance", "null")

	if recorder.Code != http.StatusNoContent {

		t.Errorf("OPTIONS status = %d, want 204", recorder.Code)
	}

	if got := recorder.Header().Get("Access-Control-Allow-Origin"); got != "null" {

		t.Errorf("OPTIONS allow-origin = %q, want null", got)
	}

	if recorder.Body.Len() != 0 {

		t.Errorf("OPTIONS body = %q, want empty", recorder.Body.String())
	}
}

func TestMethodNotAllowedAndNotFound(t *testing.T) {

	server := newTestServer()

	recorder := doRequest(server, http.MethodPost, "/performance", "")

	if recorder.Code != http.StatusMethodNotAllowed {

		t.Errorf("POST status = %d, want 405", recorder.Code)
	}

	recorder = doRequest(server, http.MethodGet, "/nope", "")

	if recorder.Code != http.StatusNotFound {

		t.Errorf("unknown path status = %d, want 404", recorder.Code)
	}

	if recorder.Body.String() != `{"error":"Not found"}` {

		t.Errorf("404 body = %q", recorder.Body.String())
	}
}

func TestQueryStringIsIgnored(t *testing.T) {

	// Documented divergence from upstream v1.2.1, which matched the raw
	// request target and 404ed any query string.
	recorder := doRequest(newTestServer(), http.MethodGet, "/performance?x=1", "")

	if recorder.Code != http.StatusOK {

		t.Errorf("query string status = %d, want 200", recorder.Code)
	}
}

func TestStatusShape(t *testing.T) {

	server := newTestServer()
	server.SetGPUAvailable(true)
	server.SetPaused(true)

	recorder := doRequest(server, http.MethodGet, "/status", "")

	if recorder.Code != http.StatusOK {

		t.Fatalf("status code = %d", recorder.Code)
	}

	var body map[string]any

	if err := json.Unmarshal(recorder.Body.Bytes(), &body); err != nil {

		t.Fatalf("decode status: %v", err)
	}

	for _, key := range []string{"status", "service", "port", "gpu_available", "paused", "requests", "last_request_seconds_ago", "timestamp"} {

		if _, present := body[key]; !present {

			t.Errorf("status missing key %q in %v", key, body)
		}
	}

	if body["status"] != "running" || body["gpu_available"] != true || body["paused"] != true {

		t.Errorf("unexpected status values: %v", body)
	}
}
