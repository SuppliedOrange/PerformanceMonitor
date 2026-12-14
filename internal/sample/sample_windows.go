//go:build windows

// Package sample reads the machine counters once per tick.
//
// Every reading comes from one OS call: GetSystemTimes for total CPU,
// NtQuerySystemInformation class 8 for per core CPU, GlobalMemoryStatusEx for
// memory, GetIfTable2 for every network adapter at once, and NVML in process
// for the GPU. Nothing spawns a process, which is the entire reason this
// replacement exists: the Python service ran nvidia-smi once a second.
package sample

import (
	"fmt"
	"math"
	"runtime"
	"strings"
	"sync"
	"syscall"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"

	"performancemonitor-go/internal/config"
	"performancemonitor-go/internal/frame"
	"performancemonitor-go/internal/hwinfo"
)

const (
	// classProcessorPerformance is SystemProcessorPerformanceInformation.
	classProcessorPerformance = 8

	// bytesInGiB converts bytes to the GiB unit the wallpapers display.
	bytesInGiB = 1024 * 1024 * 1024

	// minimumDiskBytes hides tiny volumes. A 133 MB removable FAT32 card, a
	// recovery partition or an EFI partition formats as "0.0 GB" and only adds
	// noise to the wallpaper. The original listed them; this is the one place
	// the disk list deliberately differs.
	minimumDiskBytes = 1 << 30

	// hwinfoInterval is how often the HWiNFO registry is re-read. HWiNFO itself
	// polls at 1000 to 2000 ms, so five seconds is still current, and the
	// registry is the one reading here that costs a file system call.
	hwinfoInterval = 5 * time.Second

	// diskInterval caches drive capacity. Free space changes far more slowly
	// than once a second, and a mapped network drive can block for tens of
	// milliseconds inside GetDiskFreeSpaceEx. Reading it every ten seconds
	// keeps the tick cheap even when the account has network drives.
	diskInterval = 10 * time.Second
)

// processorPerformanceInformation mirrors the kernel struct returned by
// NtQuerySystemInformation class 8. KernelTime includes IdleTime.
type processorPerformanceInformation struct {

	IdleTime       int64
	KernelTime     int64
	UserTime       int64
	DpcTime        int64
	InterruptTime  int64
	InterruptCount uint32
}

// memoryStatusEx mirrors MEMORYSTATUSEX.
type memoryStatusEx struct {

	Length               uint32
	MemoryLoad           uint32
	TotalPhys            uint64
	AvailPhys            uint64
	TotalPageFile        uint64
	AvailPageFile        uint64
	TotalVirtual         uint64
	AvailVirtual         uint64
	AvailExtendedVirtual uint64
}

// ifTable2 mirrors the fixed head of MIB_IF_TABLE2. The row array starts at the
// next eight byte boundary, which is already true for these two fields.
type ifTable2 struct {

	NumEntries uint32
	Level      uint32
}

var (
	modkernel32 = windows.NewLazySystemDLL("kernel32.dll")
	modntdll    = windows.NewLazySystemDLL("ntdll.dll")
	modiphlpapi = windows.NewLazySystemDLL("iphlpapi.dll")

	procGetSystemTimes           = modkernel32.NewProc("GetSystemTimes")
	procGlobalMemoryStatusEx     = modkernel32.NewProc("GlobalMemoryStatusEx")
	procGetLogicalDrives         = modkernel32.NewProc("GetLogicalDrives")
	procGetDriveType             = modkernel32.NewProc("GetDriveTypeW")
	procGetVolumeInformation     = modkernel32.NewProc("GetVolumeInformationW")
	procGetDiskFreeSpaceEx       = modkernel32.NewProc("GetDiskFreeSpaceExW")
	procNtQuerySystemInformation = modntdll.NewProc("NtQuerySystemInformation")
	procGetIfTable2              = modiphlpapi.NewProc("GetIfTable2")
	procFreeMibTable             = modiphlpapi.NewProc("FreeMibTable")
)

// Sampler owns all previous counters. It is used from a single goroutine.
type Sampler struct {

	collect config.Collect
	cores   int
	nvml    *nvml
	wddm    *wddmGpu
	backend string
	hwinfo  hwinfo.Reader
	mutex   sync.Mutex
	closed  bool
	logf    func(format string, arguments ...any)

	haveCPU    bool
	lastIdle   uint64
	lastKernel uint64
	lastUser   uint64
	lastCores  []processorPerformanceInformation

	haveNet     bool
	lastNetIn   uint64
	lastNetOut  uint64
	lastNetTime time.Time

	lastHwinfoTime time.Time
	hwinfoSensors  []frame.Sensor

	netIndexes     []uint32
	netIndexesTime time.Time

	disksCache map[string]string
	disksTime  time.Time
}

// New builds a sampler and opens the GPU library once.
//
// @param collect Which collectors are enabled.
// @param userSID Optional HWiNFO registry fallback SID.
// @param logf Log sink for one time facts such as a missing GPU driver.
// @returns A sampler ready for Next.
func New(collect config.Collect, userSID string, logf func(format string, arguments ...any)) *Sampler {

	if logf == nil {

		logf = func(string, ...any) {}
	}

	sampler := &Sampler{
		collect: collect,
		cores:   runtime.NumCPU(),
		hwinfo:  hwinfo.New(userSID),
		logf:    logf,
	}

	if collect.Psutil {

		sampler.nvml = openNVML()

		// WDDM is opened even when NVML succeeds, as a runtime fallback: a
		// driver restart that leaves NVML answering errors should degrade
		// to counter readings instead of zeros forever.

		sampler.wddm = openWDDM(logf)

		if sampler.nvml != nil {

			sampler.backend = "nvml"
			if sampler.wddm != nil {

				logf("gpu: NVML backend (WDDM fallback ready)")
			} else {

				logf("gpu: NVML backend")
			}

		} else {

			// No NVIDIA driver. Try the WDDM counters, which cover AMD and
			// Intel for load and memory, though not temperature.

			// sampler.wddm was opened above as the fallback.

			if sampler.wddm != nil {

				sampler.backend = "wddm"
				logf("gpu: WDDM backend on %s", sampler.wddm.Name())

			} else {

				sampler.backend = "none"
				logf("gpu: no backend (NVML and WDDM both unavailable)")
			}
		}
	}

	if collect.Hwinfo && len(sampler.hwinfo.Read()) == 0 {

		logf("hwinfo: no Gadget sensors found at startup")
	}

	return sampler
}

// GPUAvailable reports whether the in process GPU library opened.
//
// @returns True when GPU values are real readings.
func (s *Sampler) GPUAvailable() bool {

	s.mutex.Lock()
	defer s.mutex.Unlock()

	return s.nvml != nil || s.wddm != nil
}

// GPUBackend names the reader in use, for status and first run diagnostics.
//
// @returns "nvml", "wddm" or "none".
func (s *Sampler) GPUBackend() string {

	if s.backend == "" {

		return "none"
	}

	return s.backend
}

// Close releases the GPU libraries. It is safe to call twice.
func (s *Sampler) Close() {

	s.mutex.Lock()
	defer s.mutex.Unlock()

	if s.closed {

		return
	}

	s.closed = true

	if s.nvml != nil {

		s.nvml.Close()
		s.nvml = nil
	}

	if s.wddm != nil {

		s.wddm.Close()
		s.wddm = nil
	}
}

// Next samples every enabled collector and returns one frame.
//
// @returns The payload for this second.
func (s *Sampler) Next() frame.Payload {

	// The mutex serialises sampling against Close, so the GPU libraries are
	// never shut down from under an in-flight reading.

	s.mutex.Lock()
	defer s.mutex.Unlock()

	if s.closed {

		return frame.Payload{Timestamp: float64(time.Now().UnixNano()) / 1e9}
	}

	timestamp := float64(time.Now().UnixNano()) / 1e9

	payload := frame.Payload{Timestamp: timestamp}

	if s.collect.Psutil {

		payload.Psutil = s.psutil(timestamp)
	}

	if s.collect.Hwinfo {

		payload.Hwinfo = s.hwinfoSensorsNow()
	}

	return payload
}

// psutil builds the object the wallpapers know, with the same keys, units and
// rounding as the Python implementation.
//
// @param timestamp Frame time, reused for the inner timestamp key.
// @returns A map so the per drive keys stay dynamic.
func (s *Sampler) psutil(timestamp float64) map[string]any {

	values := make(map[string]any, 16)

	cpuTotal, cpuPerCore := s.cpu()

	values["cpu"] = cpuTotal
	values["cpu_percore"] = cpuPerCore

	memoryPercent, memoryGB := s.memory()

	values["memory"] = memoryPercent
	values["memory_gb"] = memoryGB

	// GPU. The Python service ran nvidia-smi once a second; this reads the same
	// driver values through nvml.dll inside the process.

	gpuUsage := 0.0
	gpuMemoryPercent := 0.0
	var gpuMemoryGB *string
	var gpuTemperature *float64

	if stats := s.gpu(); stats != nil {

		gpuUsage = round1(stats.Usage)
		gpuMemoryPercent = round1(stats.MemoryPercent)

		if stats.MemoryTotal > 0 {

			formatted := fmt.Sprintf(
				"%.1f GB/%.1f GB",
				float64(stats.MemoryUsed)/bytesInGiB,
				float64(stats.MemoryTotal)/bytesInGiB,
			)

			gpuMemoryGB = &formatted
		}

		if stats.HasTemperature {

			temperature := round1(stats.Temperature)
			gpuTemperature = &temperature
		}
	}

	values["gpu_usage"] = gpuUsage
	values["vram_usage"] = gpuMemoryPercent
	values["vram_gb"] = gpuMemoryGB
	values["gpu_temp"] = gpuTemperature

	upload, download := s.network()

	values["upload_speed"] = upload
	values["download_speed"] = download

	values["timestamp"] = timestamp

	for key, value := range s.disks() {

		values[key] = value
	}

	return values
}

// gpu returns the reading from whichever backend opened. NVML is preferred
// because it also has temperature; WDDM covers AMD and Intel without it.
//
// @returns The GPU reading, or nil when no backend is available.
func (s *Sampler) gpu() *gpuStats {

	if stats := s.nvml.Read(); stats != nil {

		return stats
	}

	return s.wddm.Read()
}

// cpu returns total and per core busy percentages since the previous call.
//
// @returns Total percent and one percent per logical core.
func (s *Sampler) cpu() (float64, []float64) {

	var idle, kernel, user windows.Filetime

	if result, _, _ := procGetSystemTimes.Call(
		uintptr(unsafe.Pointer(&idle)),
		uintptr(unsafe.Pointer(&kernel)),
		uintptr(unsafe.Pointer(&user)),
	); result == 0 {

		return 0, s.zeroCores()
	}

	idleNow := filetimeValue(idle)
	kernelNow := filetimeValue(kernel)
	userNow := filetimeValue(user)

	// The first call only establishes a baseline. The Python first call also
	// reported a near zero value because it had just started.

	if !s.haveCPU {

		s.haveCPU = true
		s.lastIdle = idleNow
		s.lastKernel = kernelNow
		s.lastUser = userNow

		// Prime the per core baseline in the same tick. Without this the first
		// sample would leave the core array empty and per core usage would need
		// a third tick to appear.

		s.lastCores = s.readCores()

		return 0, s.zeroCores()
	}

	deltaIdle := counterDelta(idleNow, s.lastIdle)
	deltaKernel := counterDelta(kernelNow, s.lastKernel)
	deltaUser := counterDelta(userNow, s.lastUser)

	s.lastIdle = idleNow
	s.lastKernel = kernelNow
	s.lastUser = userNow

	total := deltaKernel + deltaUser

	totalPercent := 0.0

	if total > 0 {

		// Kernel time includes idle time, so busy is total minus idle. Example:
		// over one second across 12 cores the total is 120 core seconds; if 60
		// of those were idle, the machine was 50 percent busy.

		busy := total - deltaIdle

		if busy > total {

			busy = total
		}

		totalPercent = round1(float64(busy) / float64(total) * 100)
	}

	return totalPercent, s.corePercents()
}

// corePercents reads per core counters and converts the delta to percentages.
//
// @returns One percent per logical core, rounded like psutil.
func (s *Sampler) corePercents() []float64 {

	current := s.readCores()

	if len(current) == 0 {

		return s.zeroCores()
	}

	percents := make([]float64, len(current))

	if len(s.lastCores) != len(current) {

		// A core count change (hotplug or a VM resize) invalidates the baseline.

		s.lastCores = make([]processorPerformanceInformation, len(current))
		copy(s.lastCores, current)

		return percents
	}

	for index, entry := range current {

		previous := s.lastCores[index]

		deltaIdle := counterDelta(uint64(entry.IdleTime), uint64(previous.IdleTime))
		deltaKernel := counterDelta(uint64(entry.KernelTime), uint64(previous.KernelTime))
		deltaUser := counterDelta(uint64(entry.UserTime), uint64(previous.UserTime))

		total := deltaKernel + deltaUser

		if total == 0 {

			continue
		}

		busy := total - deltaIdle

		if busy > total {

			busy = total
		}

		percents[index] = round1(float64(busy) / float64(total) * 100)
	}

	s.lastCores = make([]processorPerformanceInformation, len(current))
	copy(s.lastCores, current)

	return percents
}

// readCores asks the kernel for all per core counters in one call.
//
// @returns One entry per logical core, or nil on failure.
func (s *Sampler) readCores() []processorPerformanceInformation {

	entrySize := int(unsafe.Sizeof(processorPerformanceInformation{}))
	buffer := make([]processorPerformanceInformation, s.cores)
	byteSize := len(buffer) * entrySize

	var returned uint32

	status, _, _ := procNtQuerySystemInformation.Call(
		classProcessorPerformance,
		uintptr(unsafe.Pointer(&buffer[0])),
		uintptr(byteSize),
		uintptr(unsafe.Pointer(&returned)),
	)

	// Status 0xC0000004 is STATUS_INFO_LENGTH_MISMATCH: the machine has more
	// cores than the initial buffer. Resize once to what the kernel asked for.

	if status != 0 && int(returned) > byteSize {

		buffer = make([]processorPerformanceInformation, int(returned)/entrySize)
		byteSize = len(buffer) * entrySize

		status, _, _ = procNtQuerySystemInformation.Call(
			classProcessorPerformance,
			uintptr(unsafe.Pointer(&buffer[0])),
			uintptr(byteSize),
			uintptr(unsafe.Pointer(&returned)),
		)
	}

	if status != 0 || len(buffer) == 0 {

		return nil
	}

	return buffer
}

// memory reads physical memory in one call.
//
// @returns Used percent and the display string, both rounded to one decimal.
func (s *Sampler) memory() (float64, string) {

	status := memoryStatusEx{Length: uint32(unsafe.Sizeof(memoryStatusEx{}))}

	if result, _, _ := procGlobalMemoryStatusEx.Call(uintptr(unsafe.Pointer(&status))); result == 0 {

		return 0, "0.0 GB/0.0 GB"
	}

	used := status.TotalPhys - status.AvailPhys

	percent := 0.0

	if status.TotalPhys > 0 {

		percent = round1(float64(used) / float64(status.TotalPhys) * 100)
	}

	formatted := fmt.Sprintf(
		"%.1f GB/%.1f GB",
		float64(used)/bytesInGiB,
		float64(status.TotalPhys)/bytesInGiB,
	)

	return percent, formatted
}

// network sums every adapter counter and converts the delta to the unit the
// original used. Note the original labels these KB/s but computes
// bytes * 8 / 1000, which is kilobits per second. The maths is kept as is so
// the numbers on the wallpaper do not change.
//
// @returns Upload and download in kbit/s, rounded to one decimal.
func (s *Sampler) network() (float64, float64) {

	totalIn, totalOut, ok := s.interfaceOctets()

	if !ok {

		return 0, 0
	}

	now := time.Now()

	if !s.haveNet {

		s.haveNet = true
		s.lastNetIn = totalIn
		s.lastNetOut = totalOut
		s.lastNetTime = now

		return 0, 0
	}

	elapsed := now.Sub(s.lastNetTime).Seconds()

	deltaIn := counterDelta(totalIn, s.lastNetIn)
	deltaOut := counterDelta(totalOut, s.lastNetOut)

	s.lastNetIn = totalIn
	s.lastNetOut = totalOut
	s.lastNetTime = now

	if elapsed <= 0 {

		return 0, 0
	}

	upload := round1(float64(deltaOut) * 8 / 1000 / elapsed)
	download := round1(float64(deltaIn) * 8 / 1000 / elapsed)

	return upload, download
}

// interfaceOctets totals the counters psutil totaled.
//
// Windows lists one physical adapter several times in GetIfTable2, once per
// bound filter driver (QoS scheduler, WFP, and so on). Summing every row
// multiplies real traffic by the number of bindings, which is why the first
// version of this file read 2.6 Mbit/s while the Python service read 400
// kbit/s. psutil enumerates adapters with GetAdaptersAddresses and then reads
// one row per adapter index, so this does the same.
//
// @returns Total inbound bytes, total outbound bytes, and whether it worked.
func (s *Sampler) interfaceOctets() (uint64, uint64, bool) {

	indexes := s.adapterIndexes()

	if len(indexes) == 0 {

		return 0, 0, false
	}

	var table uintptr

	if result, _, _ := procGetIfTable2.Call(uintptr(unsafe.Pointer(&table))); result != 0 || table == 0 {

		return 0, 0, false
	}

	defer procFreeMibTable.Call(table)

	// The OS owns this memory; converting the returned address back to a
	// pointer through a local keeps the unsafe conversion honest.

	base := *(*unsafe.Pointer)(unsafe.Pointer(&table))
	header := (*ifTable2)(base)

	if header.NumEntries == 0 || header.NumEntries > 4096 {

		return 0, 0, false
	}

	rowSize := unsafe.Sizeof(windows.MibIfRow2{})
	rows := unsafe.Add(base, unsafe.Sizeof(ifTable2{}))

	// Keep the first row for each adapter index. Later rows for the same index
	// are the filter bindings, and they carry a copy of the same counters.

	byIndex := make(map[uint32]*windows.MibIfRow2, len(indexes))

	for index := uint32(0); index < header.NumEntries; index++ {

		row := (*windows.MibIfRow2)(unsafe.Add(rows, uintptr(index)*rowSize))

		if _, exists := byIndex[row.InterfaceIndex]; !exists {

			byIndex[row.InterfaceIndex] = row
		}
	}

	var totalIn uint64
	var totalOut uint64

	for _, index := range indexes {

		row, exists := byIndex[index]

		if !exists {

			continue
		}

		totalIn += row.InOctets
		totalOut += row.OutOctets
	}

	return totalIn, totalOut, true
}

// adapterIndexes returns the adapter list psutil uses, cached because adapters
// change far more slowly than the counters.
//
// @returns One interface index per named adapter, deduplicated by friendly name
// the same way psutil's dictionary is.
func (s *Sampler) adapterIndexes() []uint32 {

	if len(s.netIndexes) > 0 && time.Since(s.netIndexesTime) < 10*time.Second {

		return s.netIndexes
	}

	size := uint32(15 * 1024)

	// The buffer must be pointer aligned, so it is allocated as uint64 words
	// and then viewed as the adapter struct.

	var storage []uint64

	for attempt := 0; attempt < 3; attempt++ {

		storage = make([]uint64, (int(size)+7)/8)

		addresses := (*windows.IpAdapterAddresses)(unsafe.Pointer(&storage[0]))
		requested := uint32(len(storage) * 8)

		// Skip the parts of the enumeration this does not need: addresses and
		// DNS servers cost extra driver work.

		err := windows.GetAdaptersAddresses(
			windows.AF_UNSPEC,
			windows.GAA_FLAG_SKIP_ANYCAST|windows.GAA_FLAG_SKIP_MULTICAST|
				windows.GAA_FLAG_SKIP_DNS_SERVER|windows.GAA_FLAG_SKIP_UNICAST,
			0,
			addresses,
			&requested,
		)

		if err == nil {

			// psutil keys its counters by friendly name, so a duplicate name
			// keeps the last adapter, not the first. Match that.

			byName := make(map[string]uint32, 8)

			for current := addresses; current != nil; current = current.Next {

				byName[windows.UTF16PtrToString(current.FriendlyName)] = current.IfIndex
			}

			indexes := make([]uint32, 0, len(byName))

			for _, index := range byName {

				indexes = append(indexes, index)
			}

			s.netIndexes = indexes
			s.netIndexesTime = time.Now()

			return indexes
		}

		if err != windows.ERROR_BUFFER_OVERFLOW {

			return s.netIndexes
		}

		size = requested
	}

	return s.netIndexes
}

// disks reports used and total space per formatted drive, keyed like the
// original: the lower case letter plus "_disk". The result is cached for
// diskInterval because capacity is not a per second value.
//
// @returns One display string per drive, for example "1193.0 GB/1861.9 GB".
func (s *Sampler) disks() map[string]string {

	if s.disksCache != nil && time.Since(s.disksTime) < diskInterval {

		return s.disksCache
	}

	s.disksCache = s.readDisks()
	s.disksTime = time.Now()

	return s.disksCache
}

// readDisks enumerates drives once.
//
// @returns One display string per drive.
func (s *Sampler) readDisks() map[string]string {

	mask, _, _ := procGetLogicalDrives.Call()

	result := map[string]string{}

	for index := 0; index < 26; index++ {

		if mask&(1<<uint(index)) == 0 {

			continue
		}

		root := string(rune('A'+index)) + `:\`

		rootPointer, err := syscall.UTF16PtrFromString(root)

		if err != nil {

			continue
		}

		driveType, _, _ := procGetDriveType.Call(uintptr(unsafe.Pointer(rootPointer)))

		// 1 is DRIVE_NO_ROOT_DIR, 4 is DRIVE_REMOTE, 5 is DRIVE_CDROM. Remote
		// drives are skipped because the service runs as LocalSystem, which has
		// none mapped, and because a dead network share makes the query block.
		// The original service only ever reported local volumes for the same
		// reason.

		if driveType == 1 || driveType == 4 || driveType == 5 {

			continue
		}

		fileSystem := make([]uint16, 64)

		var serial uint32
		var maxComponent uint32
		var flags uint32

		infoResult, _, _ := procGetVolumeInformation.Call(
			uintptr(unsafe.Pointer(rootPointer)),
			0,
			0,
			uintptr(unsafe.Pointer(&serial)),
			uintptr(unsafe.Pointer(&maxComponent)),
			uintptr(unsafe.Pointer(&flags)),
			uintptr(unsafe.Pointer(&fileSystem[0])),
			uintptr(len(fileSystem)),
		)

		if infoResult == 0 {

			continue
		}

		if strings.TrimSpace(syscall.UTF16ToString(fileSystem)) == "" {

			continue
		}

		var freeToCaller uint64
		var total uint64
		var totalFree uint64

		spaceResult, _, _ := procGetDiskFreeSpaceEx.Call(
			uintptr(unsafe.Pointer(rootPointer)),
			uintptr(unsafe.Pointer(&freeToCaller)),
			uintptr(unsafe.Pointer(&total)),
			uintptr(unsafe.Pointer(&totalFree)),
		)

		if spaceResult == 0 || total < minimumDiskBytes {

			continue
		}

		used := total - freeToCaller
		key := strings.ToLower(string(rune('A'+index))) + "_disk"

		result[key] = fmt.Sprintf(
			"%.1f GB/%.1f GB",
			float64(used)/bytesInGiB,
			float64(total)/bytesInGiB,
		)
	}

	return result
}

// hwinfoSensorsNow refreshes the cached HWiNFO list on its slow cadence.
//
// @returns The sensor list, never nil so the JSON stays an array.
func (s *Sampler) hwinfoSensorsNow() []frame.Sensor {

	if time.Since(s.lastHwinfoTime) >= hwinfoInterval || s.hwinfoSensors == nil {

		s.hwinfoSensors = s.hwinfo.Read()
		s.lastHwinfoTime = time.Now()
	}

	return s.hwinfoSensors
}

// zeroCores returns a zero per core slice of the right length.
//
// @returns One zero per logical core.
func (s *Sampler) zeroCores() []float64 {

	return make([]float64, s.cores)
}

// filetimeValue converts a Windows FILETIME to a single 64 bit counter.
//
// @param value File time split into two halves.
// @returns 100 nanosecond ticks as one number.
func filetimeValue(value windows.Filetime) uint64 {

	return uint64(value.HighDateTime)<<32 | uint64(value.LowDateTime)
}

// counterDelta subtracts two counters, treating a reset as zero rather than
// underflowing into a huge number (an adapter reset or a core going offline).
//
// @param current New reading.
// @param previous Earlier reading.
// @returns The non negative difference.
func counterDelta(current, previous uint64) uint64 {

	if current < previous {

		return 0
	}

	return current - previous
}

// round1 rounds to one decimal, the precision psutil and the original used.
//
// @param value Raw measurement.
// @returns The rounded value, with NaN mapped to zero.
func round1(value float64) float64 {

	if math.IsNaN(value) || math.IsInf(value, 0) {

		return 0
	}

	return math.Round(value*10) / 10
}
