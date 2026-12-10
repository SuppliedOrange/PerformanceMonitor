//go:build windows

package hwinfo

import (
	"os"
	"path/filepath"
	"strings"
	"unsafe"

	"golang.org/x/sys/windows"
)

// Diagnosis is what the tray can say about HWiNFO.
//
// The three facts are deliberately separate, because the common failure is an
// installation whose Gadget reporting is not enabled: installed, not running,
// and no sensors. Reporting "HWiNFO found" in that state would be misleading.
type Diagnosis struct {

	Installed   bool
	InstallPath string
	Running     bool
	Sensors     int
}

// Diagnose inspects the install, the process list and the registry.
//
// @param userSID Optional SID passed to the registry reader.
// @returns The three facts plus the executable path when found.
func Diagnose(userSID string) Diagnosis {

	path := findInstallPath()

	return Diagnosis{
		Installed:   path != "",
		InstallPath: path,
		Running:     processRunning("HWiNFO64.exe") || processRunning("HWiNFO32.exe"),
		Sensors:     len(New(userSID).Read()),
	}
}

// findInstallPath looks for the official installer layout.
//
// @returns The executable path, or empty when HWiNFO is not installed.
func findInstallPath() string {

	candidates := []string{}

	if base := os.Getenv("ProgramFiles"); base != "" {

		candidates = append(
			candidates,
			filepath.Join(base, "HWiNFO64", "HWiNFO64.exe"),
			filepath.Join(base, "HWiNFO32", "HWiNFO32.exe"),
		)
	}

	if base := os.Getenv("ProgramFiles(x86)"); base != "" {

		candidates = append(candidates, filepath.Join(base, "HWiNFO64", "HWiNFO64.exe"))
	}

	for _, candidate := range candidates {

		info, err := os.Stat(candidate)

		if err == nil && !info.IsDir() {

			return candidate
		}
	}

	return ""
}

// processRunning reports whether a process with this executable name exists.
//
// @param name Executable file name, for example HWiNFO64.exe.
// @returns True when at least one process matches, case insensitively.
func processRunning(name string) bool {

	snapshot, err := windows.CreateToolhelp32Snapshot(windows.TH32CS_SNAPPROCESS, 0)

	if err != nil {

		return false
	}

	defer windows.CloseHandle(snapshot)

	entry := windows.ProcessEntry32{}
	entry.Size = uint32(unsafe.Sizeof(entry))

	if err := windows.Process32First(snapshot, &entry); err != nil {

		return false
	}

	for {

		executable := windows.UTF16ToString(entry.ExeFile[:])

		if strings.EqualFold(executable, name) {

			return true
		}

		if err := windows.Process32Next(snapshot, &entry); err != nil {

			break
		}
	}

	return false
}
