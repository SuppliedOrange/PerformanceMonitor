// Package frame defines the JSON payload served to Wallpaper Engine pages.
//
// The shape is fixed by the original Python PerformanceMonitor. Wallpapers in
// the wild read these keys directly, so nothing here may be renamed.
package frame

// Sensor mirrors one HWiNFO Gadget sensor entry. Only Label is guaranteed to
// be present; the others are null when the registry value is missing, which is
// what the Python implementation emitted.
type Sensor struct {

	ID       int     `json:"id"`
	Sensor   *string `json:"sensor"`
	Label    *string `json:"label"`
	Value    *string `json:"value"`
	ValueRaw *string `json:"valueraw"`
	Color    *string `json:"color"`
}

// Payload is the complete /performance response.
//
// Psutil is a map so the per drive keys (c_disk, d_disk, ...) stay dynamic, as
// they are in the original. It is nil when the psutil collector is disabled.
// Hwinfo is nil when the collector is disabled, and an empty slice when it is
// enabled but no HWiNFO sensors exist.
type Payload struct {

	Timestamp float64 `json:"timestamp"`
	Psutil    any     `json:"psutil"`
	Hwinfo    any     `json:"hwinfo"`
}
