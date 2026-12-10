// Package logfile is a size capped log writer.
//
// A service has no console, so its log is the only record of what happened. The
// Python service grew its log to 10 MB with no limit. This writer keeps one
// generation: the live file is capped, and on overflow it is renamed to .1 and
// a fresh file starts, so the pair stays under twice the cap.
package logfile

import (
	"fmt"
	"os"
	"sync"
)

// Writer appends to one file and rotates it when it passes the cap.
type Writer struct {

	mutex sync.Mutex
	path  string
	limit int64
	file  *os.File
	size  int64
}

// New opens or creates the log file.
//
// @param path Log file location.
// @param limit Maximum bytes before rotation.
// @returns A writer ready for use.
func New(path string, limit int64) (*Writer, error) {

	file, err := os.OpenFile(path, os.O_CREATE|os.O_WRONLY|os.O_APPEND, 0o644)

	if err != nil {

		return nil, fmt.Errorf("open log: %w", err)
	}

	info, err := file.Stat()

	if err != nil {

		file.Close()
		return nil, fmt.Errorf("stat log: %w", err)
	}

	return &Writer{
		path:  path,
		limit: limit,
		file:  file,
		size:  info.Size(),
	}, nil
}

// Write appends bytes, rotating first when this write would pass the cap.
//
// @param data Bytes to append.
// @returns Bytes written and any error.
func (w *Writer) Write(data []byte) (int, error) {

	w.mutex.Lock()
	defer w.mutex.Unlock()

	// Rotate before writing so a line is never split across two files.

	if w.size > 0 && w.size+int64(len(data)) > w.limit {

		if err := w.rotate(); err != nil {

			return 0, err
		}
	}

	written, err := w.file.Write(data)

	w.size += int64(written)

	return written, err
}

// rotate moves the live file aside and opens a new one.
//
// @returns An error when the old file cannot be renamed or reopened.
func (w *Writer) rotate() error {

	w.file.Close()

	// One generation only. Remove the older file before renaming so the rename
	// cannot fail on Windows, where replacing an existing file is not implicit.

	_ = os.Remove(w.path + ".1")

	if err := os.Rename(w.path, w.path+".1"); err != nil {

		// If the rename fails, keep writing to the existing file rather than
		// losing the record entirely.

		file, reopenErr := os.OpenFile(w.path, os.O_CREATE|os.O_WRONLY|os.O_APPEND, 0o644)

		if reopenErr != nil {

			return fmt.Errorf("rename log: %w", err)
		}

		w.file = file
		return nil
	}

	file, err := os.OpenFile(w.path, os.O_CREATE|os.O_WRONLY|os.O_APPEND, 0o644)

	if err != nil {

		return fmt.Errorf("reopen log: %w", err)
	}

	w.file = file
	w.size = 0

	return nil
}

// Close closes the live file.
//
// @returns Any error from closing.
func (w *Writer) Close() error {

	w.mutex.Lock()
	defer w.mutex.Unlock()

	return w.file.Close()
}
