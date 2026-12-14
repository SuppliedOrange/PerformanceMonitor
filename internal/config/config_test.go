package config

import (
	"os"
	"path/filepath"
	"testing"
)

func writeTempConfig(t *testing.T, content string) string {

	t.Helper()

	path := filepath.Join(t.TempDir(), "config.json")

	if err := os.WriteFile(path, []byte(content), 0o644); err != nil {

		t.Fatalf("write temp config: %v", err)
	}

	return path
}

func TestLoadDefaultsForMissingFile(t *testing.T) {

	path := filepath.Join(t.TempDir(), "absent.json")

	cfg, err := Load(path)

	if err != nil {

		t.Fatalf("missing file should not error: %v", err)
	}

	if cfg.Port != 5000 || !cfg.Collect.Psutil || !cfg.Collect.Hwinfo {

		t.Fatalf("unexpected defaults: %+v", cfg)
	}
}

func TestLoadMalformedFallsBackToDefaults(t *testing.T) {

	path := writeTempConfig(t, "{ not json")

	cfg, err := Load(path)

	if err == nil {

		t.Fatalf("malformed file should report an error")
	}

	if cfg.Port != 5000 || !cfg.Collect.Psutil || !cfg.Collect.Hwinfo {

		t.Fatalf("malformed file should fall back to defaults: %+v", cfg)
	}
}

func TestLoadPreservesFalseAndTrimsSID(t *testing.T) {

	path := writeTempConfig(t, `{"port":6001,"collect":{"psutil":false},"user_sid":"  S-1-5-21-1-2-1001  "}`)

	cfg, err := Load(path)

	if err != nil {

		t.Fatalf("load: %v", err)
	}

	if cfg.Port != 6001 {

		t.Errorf("port = %d, want 6001", cfg.Port)
	}

	if cfg.Collect.Psutil {

		t.Errorf("explicit false was not preserved")
	}

	if !cfg.Collect.Hwinfo {

		t.Errorf("absent hwinfo should default to true")
	}

	if cfg.UserSID != "S-1-5-21-1-2-1001" {

		t.Errorf("user_sid = %q, want trimmed SID", cfg.UserSID)
	}
}

func TestLoadInvalidPortKeepsDefault(t *testing.T) {

	for _, content := range []string{`{"port":0}`, `{"port":70000}`, `{"port":-3}`} {

		path := writeTempConfig(t, content)

		cfg, err := Load(path)

		if err != nil {

			t.Fatalf("load %s: %v", content, err)
		}

		if cfg.Port != 5000 {

			t.Errorf("%s: port = %d, want default 5000", content, cfg.Port)
		}
	}
}

func TestSaveLoadRoundTrip(t *testing.T) {

	path := filepath.Join(t.TempDir(), "config.json")

	want := Config{
		Port:    6123,
		Collect: Collect{Psutil: false, Hwinfo: false},
		UserSID: "S-1-5-21-9",
		Path:    path,
	}

	if err := Save(want); err != nil {

		t.Fatalf("save: %v", err)
	}

	got, err := Load(path)

	if err != nil {

		t.Fatalf("load after save: %v", err)
	}

	if got.Port != want.Port || got.Collect != want.Collect || got.UserSID != want.UserSID {

		t.Errorf("round trip mismatch: got %+v want %+v", got, want)
	}
}

func TestSavePreservesUnknownKeys(t *testing.T) {

	path := writeTempConfig(t, `{"port":5000,"note":"keep me","future":{"x":1}}`)

	cfg := Config{
		Port:    5001,
		Collect: Collect{Psutil: true, Hwinfo: true},
		Path:    path,
	}

	if err := Save(cfg); err != nil {

		t.Fatalf("save: %v", err)
	}

	raw, err := os.ReadFile(path)

	if err != nil {

		t.Fatalf("read saved config: %v", err)
	}

	text := string(raw)

	for _, fragment := range []string{`"note": "keep me"`, `"future"`, `"port": 5001`} {

		found := false

		for i := 0; i+len(fragment) <= len(text); i++ {

			if text[i:i+len(fragment)] == fragment {

				found = true
				break
			}
		}

		if !found {

			t.Errorf("saved config missing %s:\n%s", fragment, text)
		}
	}
}
