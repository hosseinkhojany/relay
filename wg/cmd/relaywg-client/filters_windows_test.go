package main

import (
	"strings"
	"testing"
)

func TestTheFilterScriptTouchesOnlyRelaysAdapterAndTheListedFilters(t *testing.T) {
	script := filterUnbindScript("Relay", interceptingFilters)
	for _, want := range []string{
		"Get-NetAdapterBinding -Name 'Relay'",
		"Disable-NetAdapterBinding -Name 'Relay' -ComponentID $b.ComponentID -ErrorAction Stop",
		"'nt_ndiswgc'",
		"$_.Enabled -and ($ids -contains $_.ComponentID)",
	} {
		if !strings.Contains(script, want) {
			t.Fatalf("script lacks %q:\n%s", want, script)
		}
	}
	// Never a wildcard and never another adapter.
	if strings.Contains(script, "-Name *") || strings.Contains(script, "Get-NetAdapter |") {
		t.Fatalf("script reaches beyond Relay's adapter:\n%s", script)
	}
}

func TestAnAdapterNameCannotBreakOutOfItsQuotes(t *testing.T) {
	script := filterUnbindScript("Relay'; Remove-Item C:\\ -Recurse; '", []string{"nt_ndiswgc"})
	if !strings.Contains(script, "-Name 'Relay''; Remove-Item C:\\ -Recurse; '''") {
		t.Fatalf("name was not escaped:\n%s", script)
	}
}

func TestPowerShellComesFromTheSystemDirectory(t *testing.T) {
	path, err := systemPowerShell()
	if err != nil {
		t.Skipf("no Windows PowerShell here: %v", err)
	}
	if !strings.HasSuffix(strings.ToLower(path), `\system32\windowspowershell\v1.0\powershell.exe`) {
		t.Fatalf("unexpected PowerShell path %q", path)
	}
}
