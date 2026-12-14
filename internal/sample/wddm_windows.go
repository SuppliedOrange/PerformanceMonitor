//go:build windows

package sample

import (
	"fmt"
	"math"
	"os"
	"strconv"
	"strings"
	"syscall"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

// PDH status codes and formats used by the WDDM GPU counters.
const (
	pdhFormatDouble = 0x00000200
	pdhFormatLarge  = 0x00000400
	pdhMoreData     = 0x800007D2
)

// wddmInterval keeps the GPU counters on a slower cadence than the frame. The
// wildcard arrays have one entry per process per engine, so reading them every
// second is wasted work; GPU load does not need better than two seconds.
const wddmInterval = 2 * time.Second

// pdhFmtCounterValue mirrors PDH_FMT_COUNTERVALUE: a status word, padding, then
// a union interpreted as double or uint64.
type pdhFmtCounterValue struct {

	Status  uint32
	Padding uint32
	Value   uint64
}

// pdhFmtCounterValueItem mirrors PDH_FMT_COUNTERVALUE_ITEM_W.
type pdhFmtCounterValueItem struct {

	Name  *uint16
	Value pdhFmtCounterValue
}

// dxgiAdapterDesc1 mirrors DXGI_ADAPTER_DESC1 up to the fields we need.
type dxgiAdapterDesc1 struct {

	Description           [128]uint16
	VendorID              uint32
	DeviceID              uint32
	SubSysID              uint32
	Revision              uint32
	DedicatedVideoMemory  uintptr
	DedicatedSystemMemory uintptr
	SharedSystemMemory    uintptr
	AdapterLuid           int64
	Flags                 uint32
}

// guid is a Windows GUID.
type guid struct {

	Data1 uint32
	Data2 uint16
	Data3 uint16
	Data4 [8]byte
}

// iidIDXGIFactory1 is {770aae78-f26f-4dba-a829-253c83d1b387}.
var iidIDXGIFactory1 = guid{
	Data1: 0x770aae78,
	Data2: 0xf26f,
	Data3: 0x4dba,
	Data4: [8]byte{0xa8, 0x29, 0x25, 0x3c, 0x83, 0xd1, 0xb3, 0x87},
}

var (
	modpdh  = windows.NewLazySystemDLL("pdh.dll")
	moddxgi = windows.NewLazySystemDLL("dxgi.dll")

	procPdhOpenQuery                = modpdh.NewProc("PdhOpenQueryW")
	procPdhCloseQuery               = modpdh.NewProc("PdhCloseQuery")
	procPdhAddEnglishCounter        = modpdh.NewProc("PdhAddEnglishCounterW")
	procPdhCollectQueryData         = modpdh.NewProc("PdhCollectQueryData")
	procPdhGetFormattedCounterArray = modpdh.NewProc("PdhGetFormattedCounterArrayW")

	procCreateDXGIFactory1 = moddxgi.NewProc("CreateDXGIFactory1")
)

// wddmGpu reads GPU load and dedicated memory through the Windows performance
// counters, which work for AMD, Intel and NVIDIA without a vendor library.
type wddmGpu struct {

	query         uintptr
	engineCounter uintptr
	memoryCounter uintptr

	primary string
	totals  map[string]uint64
	name    string

	logf  func(format string, arguments ...any)
	debug bool

	last   time.Time
	cached gpuStats
}

// openWDDM opens the GPU counters and finds the primary adapter. It returns nil
// when the platform has no GPU counter set or DXGI cannot enumerate adapters.
//
// @param logf Log sink, used only when PERFMON_GPU_DEBUG is set.
// @returns A reader, or nil when unsupported.
func openWDDM(logf func(format string, arguments ...any)) *wddmGpu {

	totals, names, primary := dxgiAdapters()

	if len(totals) == 0 || primary == "" {

		return nil
	}

	query := new(uintptr)

	if status, _, _ := procPdhOpenQuery.Call(0, 0, uintptr(unsafe.Pointer(query))); status != 0 {

		return nil
	}

	engine := new(uintptr)
	memory := new(uintptr)

	enginePath, _ := windows.UTF16PtrFromString(`\GPU Engine(*)\Utilization Percentage`)
	memoryPath, _ := windows.UTF16PtrFromString(`\GPU Adapter Memory(*)\Dedicated Usage`)

	if status, _, _ := procPdhAddEnglishCounter.Call(
		*query,
		uintptr(unsafe.Pointer(enginePath)),
		0,
		uintptr(unsafe.Pointer(engine)),
	); status != 0 {

		_, _, _ = procPdhCloseQuery.Call(*query)
		return nil
	}

	if status, _, _ := procPdhAddEnglishCounter.Call(
		*query,
		uintptr(unsafe.Pointer(memoryPath)),
		0,
		uintptr(unsafe.Pointer(memory)),
	); status != 0 {

		_, _, _ = procPdhCloseQuery.Call(*query)
		return nil
	}

	// Prime the rate counters so the next read has an interval to divide by.
	_, _, _ = procPdhCollectQueryData.Call(*query)

	reader := &wddmGpu{
		query:         *query,
		engineCounter: *engine,
		memoryCounter: *memory,
		primary:       primary,
		totals:        totals,
		name:          names[primary],
		logf:          logf,
		debug:         os.Getenv("PERFMON_GPU_DEBUG") != "",
	}

	reader.debugf("primary %s (%s), total %d bytes", primary, reader.name, totals[primary])

	return reader
}

// Read returns GPU usage and memory for the primary adapter, cached for two
// seconds.
//
// @returns The reading, or nil when the counters cannot be read.
func (w *wddmGpu) Read() *gpuStats {

	if w == nil {

		return nil
	}

	if !w.last.IsZero() && time.Since(w.last) < wddmInterval {

		cached := w.cached
		return &cached
	}

	if status, _, _ := procPdhCollectQueryData.Call(w.query); status != 0 {

		return &w.cached
	}

	w.last = time.Now()

	// Engine load is per process per engine. Sum per engine type, then take the
	// busiest engine, which is how Task Manager reports one GPU percentage.

	engineItems := w.readArray(w.engineCounter, pdhFormatDouble, "engine")
	memoryItems := w.readArray(w.memoryCounter, pdhFormatLarge, "memory")

	engineTotals := map[string]float64{}

	for _, item := range engineItems {

		luid, ok := instanceLuid(item.name)

		if !ok || luid != w.primary {

			continue
		}

		engineType := engineType(item.name)

		engineTotals[engineType] += item.value
	}

	busiest := 0.0

	for _, value := range engineTotals {

		if value > busiest {

			busiest = value
		}
	}

	busiest = math.Max(0, math.Min(100, busiest))

	// Dedicated usage is per adapter, in bytes. Sum the physical entries for the
	// primary LUID in case a device exposes more than one.

	var used uint64

	for _, item := range memoryItems {

		luid, ok := instanceLuid(item.name)

		if !ok || luid != w.primary {

			continue
		}

		used += uint64(item.value)
	}

	total := w.totals[w.primary]

	percent := 0.0

	if total > 0 {

		percent = round1(float64(used) / float64(total) * 100)
	}

	w.cached = gpuStats{
		Usage:         round1(busiest),
		MemoryPercent: percent,
		MemoryUsed:    used,
		MemoryTotal:   total,
	}

	w.debugf("stats usage %.1f used %d total %d", busiest, used, total)

	return &w.cached
}

// debugf writes one diagnostic line when PERFMON_GPU_DEBUG is set.
//
// @param format Printf style format.
// @param arguments Format arguments.
func (w *wddmGpu) debugf(format string, arguments ...any) {

	if !w.debug || w.logf == nil {

		return
	}

	w.logf("wddm: "+format, arguments...)
}

// Name reports the adapter chosen for the reading.
//
// @returns The adapter description, for the log.
func (w *wddmGpu) Name() string {

	if w == nil {

		return ""
	}

	return w.name
}

// Close releases the PDH query. Safe on nil.
func (w *wddmGpu) Close() {

	if w == nil || w.query == 0 {

		return
	}

	_, _, _ = procPdhCloseQuery.Call(w.query)

	w.query = 0
}

// pdhItem is one decoded counter array entry.
type pdhItem struct {

	name  string
	value float64
}

// readArray reads one wildcard counter into items.
//
// @param counter PDH counter handle.
// @param format PDH_FMT_DOUBLE or PDH_FMT_LARGE.
// @param label Name used in debug output.
// @returns The entries, empty on failure.
func (w *wddmGpu) readArray(counter uintptr, format uint32, label string) []pdhItem {

	size := new(uint32)
	count := new(uint32)

	status, _, _ := procPdhGetFormattedCounterArray.Call(
		counter,
		uintptr(format),
		uintptr(unsafe.Pointer(size)),
		uintptr(unsafe.Pointer(count)),
		0,
	)

	w.debugf("%s first status %#x size %d count %d", label, uint32(status), *size, *count)

	if uint32(status) != pdhMoreData || *size == 0 || *count == 0 {

		return nil
	}

	// The returned buffer must stay put while the items are read, so it lives on
	// the heap. It is over allocated as uint64 words to guarantee alignment.

	words := make([]uint64, (int(*size)+7)/8)

	status, _, _ = procPdhGetFormattedCounterArray.Call(
		counter,
		uintptr(format),
		uintptr(unsafe.Pointer(size)),
		uintptr(unsafe.Pointer(count)),
		uintptr(unsafe.Pointer(&words[0])),
	)

	w.debugf("%s second status %#x count %d", label, uint32(status), *count)

	if status != 0 {

		return nil
	}

	items := unsafe.Slice(
		(*pdhFmtCounterValueItem)(unsafe.Pointer(&words[0])),
		int(*count),
	)

	result := make([]pdhItem, 0, len(items))

	for _, item := range items {

		name := windows.UTF16PtrToString(item.Name)

		if format == pdhFormatDouble {

			result = append(result, pdhItem{
				name:  name,
				value: math.Float64frombits(item.Value.Value),
			})

			continue
		}

		result = append(result, pdhItem{
			name:  name,
			value: float64(item.Value.Value),
		})
	}

	return result
}

// instanceLuid extracts the adapter LUID from a counter instance name, for
// example luid_0x00000000_0x00018dec_phys_0.
//
// @param instance Counter instance name.
// @returns A normalised key such as "00000000_00018dec", and whether it parsed.
func instanceLuid(instance string) (string, bool) {

	index := strings.Index(instance, "luid_0x")

	if index < 0 {

		return "", false
	}

	rest := instance[index+len("luid_0x"):]
	parts := strings.SplitN(rest, "_", 3)

	if len(parts) < 2 || !strings.HasPrefix(parts[1], "0x") {

		return "", false
	}

	high, highErr := strconv.ParseUint(parts[0], 16, 32)
	low, lowErr := strconv.ParseUint(parts[1][2:], 16, 32)

	if highErr != nil || lowErr != nil {

		return "", false
	}

	return fmt.Sprintf("%08x_%08x", high, low), true
}

// engineType extracts the engtype suffix, for example 3d or copy.
//
// @param instance Counter instance name.
// @returns The lower case engine type, or "other" when absent.
func engineType(instance string) string {

	const marker = "_engtype_"

	index := strings.LastIndex(instance, marker)

	if index < 0 {

		return "other"
	}

	return strings.ToLower(instance[index+len(marker):])
}

// dxgiAdapters enumerates hardware adapters with their dedicated VRAM.
//
// @returns A map of LUID key to bytes, names by key, and the primary LUID.
func dxgiAdapters() (map[string]uint64, map[string]string, string) {

	totals := map[string]uint64{}
	names := map[string]string{}

	factory := new(uintptr)

	if result, _, _ := procCreateDXGIFactory1.Call(
		uintptr(unsafe.Pointer(&iidIDXGIFactory1)),
		uintptr(unsafe.Pointer(factory)),
	); result != 0 || *factory == 0 {

		return totals, names, ""
	}

	defer comRelease(*factory)

	for index := uintptr(0); index < 16; index++ {

		adapter := new(uintptr)

		// IDXGIFactory1::EnumAdapters1 is vtable slot 12.
		if result := comCall(*factory, 12, index, uintptr(unsafe.Pointer(adapter))); result != 0 || *adapter == 0 {

			break
		}

		desc := new(dxgiAdapterDesc1)

		// IDXGIAdapter1::GetDesc1 is vtable slot 10.
		if result := comCall(*adapter, 10, uintptr(unsafe.Pointer(desc))); result == 0 {

			// Flags 0x1 and 0x2 mark remote and software adapters, which have
			// no VRAM of their own. Zero-dedicated adapters are still kept:
			// integrated GPUs report 0 here, and their usage counters are
			// the whole point of this backend on such machines.

			if desc.Flags&0x3 == 0 {

				key := luidKey(desc.AdapterLuid)

				totals[key] = uint64(desc.DedicatedVideoMemory)
				names[key] = windows.UTF16ToString(desc.Description[:])
			}
		}

		comRelease(*adapter)
	}

	return totals, names, pickPrimaryAdapter(totals, names)
}

// pickPrimaryAdapter chooses the adapter the counters are read for. The
// diagnostic PERFMON_GPU_ADAPTER environment variable selects by case
// insensitive substring of the adapter description. Otherwise the adapter
// with the most dedicated memory wins, ties broken by LUID key so the choice
// is stable; a machine whose adapters all report zero dedicated memory (a
// lone integrated GPU) still gets its first adapter by that ordering.
//
// @param totals Adapter LUID key to dedicated bytes.
// @param names Adapter LUID key to description.
// @returns The chosen LUID key, or empty when there are no adapters.
func pickPrimaryAdapter(totals map[string]uint64, names map[string]string) string {

	if wanted := strings.TrimSpace(os.Getenv("PERFMON_GPU_ADAPTER")); wanted != "" {

		lowered := strings.ToLower(wanted)

		for key, name := range names {

			if strings.Contains(strings.ToLower(name), lowered) {

				return key
			}
		}
	}

	best := ""

	for key, total := range totals {

		if best == "" || total > totals[best] || (total == totals[best] && key < best) {

			best = key
		}
	}

	return best
}

// luidKey normalises a DXGI LUID to the same form the PDH instances use.
//
// @param luid The adapter LUID.
// @returns An eight digit high part and eight digit low part.
func luidKey(luid int64) string {

	return fmt.Sprintf("%08x_%08x", uint32(uint64(luid)>>32), uint32(luid))
}

// comCall invokes one COM vtable method.
//
// @param object COM interface pointer.
// @param slot Vtable slot index.
// @param arguments Method arguments after the interface pointer.
// @returns The HRESULT style result.
func comCall(object uintptr, slot uintptr, arguments ...uintptr) uintptr {

	vtable := *(*uintptr)(pointerFromUintptr(object))
	method := *(*uintptr)(pointerFromUintptr(vtable + slot*unsafe.Sizeof(uintptr(0))))

	callArguments := append([]uintptr{object}, arguments...)

	result, _, _ := syscall.SyscallN(method, callArguments...)

	return result
}

// pointerFromUintptr converts an address back to a pointer without a direct
// uintptr to unsafe.Pointer conversion, which go vet rejects. The value is not
// moved: COM objects and OS buffers live outside the Go heap.
//
// @param value Address returned by a COM call or a vtable read.
// @returns A pointer to that memory.
func pointerFromUintptr(value uintptr) unsafe.Pointer {

	return *(*unsafe.Pointer)(unsafe.Pointer(&value))
}

// comRelease calls IUnknown::Release.
//
// @param object COM interface pointer.
func comRelease(object uintptr) {

	if object != 0 {

		_ = comCall(object, 2)
	}
}
