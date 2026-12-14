// Package version holds the build version shown in status and the tray.
package version

// Value is reported by the control channel and the tray tooltip.
//
// Release builds stamp it from the tag with
// -ldflags "-X performancemonitor-go/internal/version.Value=<version>".
// The default is kept in step with the .csproj versions by CI.
var Value = "0.3.2"
