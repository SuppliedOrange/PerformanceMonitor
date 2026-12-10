//go:build windows

package sample

import (
	"os"
	"path/filepath"
	"strings"
	"unsafe"

	"golang.org/x/sys/windows"
)

// nvmlSuccess is NVML_SUCCESS.
const nvmlSuccess = 0

// nvmlUtilization mirrors nvmlUtilization_t.
type nvmlUtilization struct {

	GPU    uint32
	Memory uint32
}

// nvmlMemory mirrors nvmlMemory_t.
type nvmlMemory struct {

	Total uint64
	Free  uint64
	Used  uint64
}

// gpuStats is the first GPU, which is what the Python service read from the
// first line of nvidia-smi output. HasTemperature is false when the backend
// cannot read a temperature.
type gpuStats struct {

	Usage          float64
	MemoryPercent  float64
	MemoryUsed     uint64
	MemoryTotal    uint64
	Temperature    float64
	HasTemperature bool
}

// nvml talks to the NVIDIA driver in process. Spawning nvidia-smi.exe costs
// about 50 ms on this machine, every second, which was the single largest cost
// in the Python service.
type nvml struct {

	dll *windows.LazyDLL

	handle uintptr

	init      *windows.LazyProc
	shutdown  *windows.LazyProc
	getCount  *windows.LazyProc
	getHandle *windows.LazyProc
	getUtil   *windows.LazyProc
	getMemory *windows.LazyProc
	getTemp   *windows.LazyProc
}

// openNVML loads and initialises the driver library.
//
// @returns A reader, or nil when no NVIDIA driver is installed or reachable.
func openNVML() *nvml {

	// Diagnostic override: force the cross vendor WDDM path on a machine that
	// also has NVML, so the fallback can be compared against the same hardware.
	if strings.EqualFold(os.Getenv("PERFMON_GPU_BACKEND"), "wddm") {

		return nil
	}

	candidates := []string{
		filepath.Join(os.Getenv("SystemRoot"), "System32", "nvml.dll"),
		`C:\Program Files\NVIDIA Corporation\NVSMI\nvml.dll`,
	}

	var library *windows.LazyDLL

	for _, candidate := range candidates {

		if _, err := os.Stat(candidate); err == nil {

			library = windows.NewLazyDLL(candidate)
			break
		}
	}

	if library == nil {

		return nil
	}

	reader := &nvml{
		dll:       library,
		init:      library.NewProc("nvmlInit_v2"),
		shutdown:  library.NewProc("nvmlShutdown"),
		getCount:  library.NewProc("nvmlDeviceGetCount_v2"),
		getHandle: library.NewProc("nvmlDeviceGetHandleByIndex_v2"),
		getUtil:   library.NewProc("nvmlDeviceGetUtilizationRates"),
		getMemory: library.NewProc("nvmlDeviceGetMemoryInfo"),
		getTemp:   library.NewProc("nvmlDeviceGetTemperature"),
	}

	if result, _, _ := reader.init.Call(); result != nvmlSuccess {

		return nil
	}

	var count uint32

	if result, _, _ := reader.getCount.Call(uintptr(unsafe.Pointer(&count))); result != nvmlSuccess || count == 0 {

		reader.Close()
		return nil
	}

	var handle uintptr

	// Index 0 is the first GPU, matching the first line of nvidia-smi output.

	if result, _, _ := reader.getHandle.Call(0, uintptr(unsafe.Pointer(&handle))); result != nvmlSuccess {

		reader.Close()
		return nil
	}

	reader.handle = handle

	return reader
}

// Read samples the GPU. These are shared memory reads inside the driver, so the
// whole thing costs microseconds.
//
// @returns The first GPU reading, or nil when the library is missing.
func (n *nvml) Read() *gpuStats {

	if n == nil {

		return nil
	}

	stats := &gpuStats{}

	var utilization nvmlUtilization

	if result, _, _ := n.getUtil.Call(
		n.handle,
		uintptr(unsafe.Pointer(&utilization)),
	); result == nvmlSuccess {

		stats.Usage = float64(utilization.GPU)
	}

	var memory nvmlMemory

	if result, _, _ := n.getMemory.Call(
		n.handle,
		uintptr(unsafe.Pointer(&memory)),
	); result == nvmlSuccess {

		stats.MemoryUsed = memory.Used
		stats.MemoryTotal = memory.Total

		if memory.Total > 0 {

			// Percent used, in the same shape nvidia-smi reports it.

			stats.MemoryPercent = float64(memory.Used) / float64(memory.Total) * 100
		}
	}

	var temperature uint32

	// Sensor 0 is the GPU core sensor on consumer cards.

	if result, _, _ := n.getTemp.Call(
		n.handle,
		0,
		uintptr(unsafe.Pointer(&temperature)),
	); result == nvmlSuccess {

		stats.Temperature = float64(temperature)
		stats.HasTemperature = true
	}

	return stats
}

// Close shuts the library down. Safe on nil.
func (n *nvml) Close() {

	if n == nil {

		return
	}

	n.shutdown.Call()
}
