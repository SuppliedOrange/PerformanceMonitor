// Package config reads the same config.json the Python service used.
//
// The file lives in %ProgramData%\PerformanceMonitor. Every field is optional:
// a missing file, or a file without a field, keeps the original defaults, so an
// existing installation needs no changes.
package config

import (
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"
)

// Collect says which data sources to serve. These names match the Python keys.
type Collect struct {

	Psutil bool
	Hwinfo bool
}

// Config is the effective configuration.
type Config struct {

	Port    int
	Collect Collect
	UserSID string
	Path    string
}

// Directory returns the data directory shared with the Python service.
//
// @returns The ProgramData folder for PerformanceMonitor.
func Directory() string {

	base := os.Getenv("ProgramData")

	if base == "" {

		base = `C:\ProgramData`
	}

	return filepath.Join(base, "PerformanceMonitor")
}

// DefaultPath returns the config file location.
//
// @returns Full path to config.json.
func DefaultPath() string {

	return filepath.Join(Directory(), "config.json")
}

// DefaultLogPath returns the log file location. The name is different from the
// Python log so an old 10 MB file is not appended to.
//
// @returns Full path to the Go log file.
func DefaultLogPath() string {

	return filepath.Join(Directory(), "performance_monitor_go.log")
}

// Default returns the built in configuration, matching the Python defaults.
//
// @returns A usable config with no file present.
func Default() Config {

	return Config{
		Port: 5000,
		Collect: Collect{
			Psutil: true,
			Hwinfo: true,
		},
		Path: DefaultPath(),
	}
}

// fileShape is the on disk JSON. Pointer booleans distinguish "absent" from
// "false", because false is a meaningful setting.
type fileShape struct {

	Port    *int   `json:"port"`
	Collect struct {

		Psutil *bool `json:"psutil"`
		Hwinfo *bool `json:"hwinfo"`
	} `json:"collect"`
	UserSID *string `json:"user_sid"`
}

// Load reads the config file, falling back to defaults for anything absent.
//
// @param path Config file path, or empty for the default location.
// @returns The effective config and an error only for a malformed file.
func Load(path string) (Config, error) {

	result := Default()

	if path == "" {

		path = result.Path
	}

	result.Path = path

	raw, err := os.ReadFile(path)

	if err != nil {

		if os.IsNotExist(err) {

			return result, nil
		}

		return result, fmt.Errorf("read config: %w", err)
	}

	// A malformed file is a real error: silently using defaults would hide a
	// typo that changes the port out from under the wallpapers.

	var shape fileShape

	if err := json.Unmarshal(raw, &shape); err != nil {

		return result, fmt.Errorf("parse config: %w", err)
	}

	if shape.Port != nil && *shape.Port > 0 && *shape.Port < 65536 {

		result.Port = *shape.Port
	}

	if shape.Collect.Psutil != nil {

		result.Collect.Psutil = *shape.Collect.Psutil
	}

	if shape.Collect.Hwinfo != nil {

		result.Collect.Hwinfo = *shape.Collect.Hwinfo
	}

	if shape.UserSID != nil {

		result.UserSID = strings.TrimSpace(*shape.UserSID)
	}

	return result, nil
}

// saveShape is the document written back to disk by the settings dialog.
type saveShape struct {

	Port    int `json:"port"`
	Collect struct {

		Psutil bool `json:"psutil"`
		Hwinfo bool `json:"hwinfo"`
	} `json:"collect"`
	UserSID string `json:"user_sid"`
}

// Save writes the configuration atomically, so a reader never sees a half
// written file.
//
// @param cfg Configuration to persist.
// @returns Any error from creating, writing or renaming the file.
func Save(cfg Config) error {

	var shape saveShape

	shape.Port = cfg.Port
	shape.Collect.Psutil = cfg.Collect.Psutil
	shape.Collect.Hwinfo = cfg.Collect.Hwinfo
	shape.UserSID = cfg.UserSID

	raw, err := encodePreservingUnknownKeys(cfg.Path, shape)

	if err != nil {

		return fmt.Errorf("encode config: %w", err)
	}

	raw = append(raw, '\n')

	if err := os.MkdirAll(filepath.Dir(cfg.Path), 0o755); err != nil {

		return fmt.Errorf("create config folder: %w", err)
	}

	temporary := cfg.Path + ".tmp"

	if err := os.WriteFile(temporary, raw, 0o644); err != nil {

		return fmt.Errorf("write config: %w", err)
	}

	if err := os.Rename(temporary, cfg.Path); err != nil {

		_ = os.Remove(temporary)
		return fmt.Errorf("replace config: %w", err)
	}

	return nil
}

// encodePreservingUnknownKeys marshals the known settings while keeping any
// other top level keys already present in the file, so a settings save never
// silently drops keys written by hand or by a future version.
//
// @param path Existing config file, read for its unknown keys.
// @param shape The known settings to write.
// @returns The encoded document without a trailing newline.
func encodePreservingUnknownKeys(path string, shape saveShape) ([]byte, error) {

	preserved := map[string]json.RawMessage{}

	if existing, err := os.ReadFile(path); err == nil {

		// A malformed existing file contributes no preserved keys; the known
		// settings are still written in full below.

		_ = json.Unmarshal(existing, &preserved)
	}

	shapeRaw, err := json.Marshal(shape)

	if err != nil {

		return nil, err
	}

	known := map[string]json.RawMessage{}

	if err := json.Unmarshal(shapeRaw, &known); err != nil {

		return nil, err
	}

	for key, value := range known {

		preserved[key] = value
	}

	return json.MarshalIndent(preserved, "", "  ")
}
