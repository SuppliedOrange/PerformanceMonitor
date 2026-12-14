package logfile

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestRotationKeepsOneGeneration(t *testing.T) {

	path := filepath.Join(t.TempDir(), "test.log")

	writer, err := New(path, 100)

	if err != nil {

		t.Fatalf("new writer: %v", err)
	}

	line := strings.Repeat("x", 60) + "\n"

	for i := 0; i < 5; i++ {

		if _, err := writer.Write([]byte(line)); err != nil {

			t.Fatalf("write %d: %v", i, err)
		}
	}

	if err := writer.Close(); err != nil {

		t.Fatalf("close: %v", err)
	}

	if _, err := os.Stat(path + ".1"); err != nil {

		t.Errorf("rotated generation missing: %v", err)
	}

	info, err := os.Stat(path)

	if err != nil {

		t.Fatalf("stat live log: %v", err)
	}

	if info.Size() > 100 {

		t.Errorf("live log size = %d, want <= cap 100", info.Size())
	}

	if _, err := os.Stat(path + ".2"); !os.IsNotExist(err) {

		t.Errorf("second generation should not exist, stat err = %v", err)
	}
}

func TestWriteAfterCloseFailsWithoutPanic(t *testing.T) {

	path := filepath.Join(t.TempDir(), "test.log")

	writer, err := New(path, 100)

	if err != nil {

		t.Fatalf("new writer: %v", err)
	}

	if err := writer.Close(); err != nil {

		t.Fatalf("close: %v", err)
	}

	if _, err := writer.Write([]byte("after close\n")); err == nil {

		t.Errorf("write after close should error")
	}
}
