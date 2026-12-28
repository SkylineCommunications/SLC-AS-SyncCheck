# SLC-AS-SyncCheck

## About

This automation script verifies the synchronization of element and service files across a DataMiner System (including Failover Agents).

It is intended to troubleshoot the following errors in large clusters:

- Errors related to duplicate service or element IDs
- Errors occurring when new services reuse the name of old services
- Synchronization errors related to services or elements

The script produces a per-run report grouped by DMA under `C:\Skyline_Data\SyncCheckResults\`. If that report cannot be written, the script ends as failed.

For more information, see [Sync Check](https://aka.dataminer.services/Sync_Check).

## Key Features

- **Detect duplicate IDs**: Identify duplicate service or element IDs across a DataMiner System.
- **Catch service reuse errors**: Flag issues when a new service reuses the name of an old, removed service.
- **Verify synchronization**: Check elements and services for synchronization errors, including across Failover Agents.
- **Generate per-DMA reports**: Produce a structured report grouped by DMA for easy review.
- **Support large clusters**: Built to troubleshoot synchronization issues in large, multi-DMA clusters.
- **Preflight checks**: Stops on DataMiner Systems with Swarming enabled, and warns (without stopping) when the regional settings differ between DMA hosts.

## Preflight checks

Before any folder is scanned, the script runs two checks. Their results appear in the PREFLIGHT section at the top of the report.

- **Swarming**: Sync Check is not intended for use on DataMiner Systems with [Swarming](https://docs.dataminer.services/dataminer/Administrator_guide/Swarming/Swarming.html) enabled. If Swarming is enabled, the script stops with the message "Sync Check is not intended for use on DataMiner Systems with Swarming enabled.", writes a report marked `SKIPPED`, and checks no folders. If the Swarming status cannot be confirmed, the script also stops, and the report is marked `NOT STARTED`.
- **Regional settings**: For every physical DMA host, including both Failover Agents, the script reads the system locale (LCID), the ANSI code page, and the Windows time zone ID, and reports any differences or values it could not read. These are warnings only. The sync check still runs, and nothing is changed on any host. The values are the ones configured in the registry, so a host with a pending reboot can still be running with different live values. See [time requirements](https://docs.dataminer.services/dataminer/Reference/DataMiner_Compute_Requirements.html#time) and [code pages](https://docs.dataminer.services/develop/devguide/Connector/AdvancedCodePages.html).

## Username

The username parameter can be specified in the following ways:

- `alice` (local account)
- `.\alice` (explicit local account)
- `MYDOMAIN\alice` (Active Directory, NETBIOS down-level)
- `alice@corp.example.com` (Active Directory, UPN)

## Prerequisites

- DataMiner 10.4.0.0 (build 14003) or later.
- A Windows account with local Administrator rights on the remote DMAs. The script accesses the `C:\Skyline DataMiner` folder through the administrative UNC share `\\<DMA-IP>\c$`.
- To read the regional settings of remote DMAs, the script uses read-only remote WMI (DCOM, `root\default:StdRegProv`) with the same account. This has separate requirements from the UNC share: the firewall must allow remote WMI/DCOM, and for a local (non-domain) account, remote UAC must allow administrative access. See [Connecting to WMI on a remote computer](https://learn.microsoft.com/en-us/windows/win32/wmisdk/connecting-to-wmi-on-a-remote-computer). If WMI is not available, the report shows a warning for that host and the sync check continues. A local account is only used for hosts whose Windows computer name was reported by the host itself; the partner host of a Failover pair is then not read, so use `DOMAIN\user` or `user@domain` to cover it. Without a Username, remote hosts are not read. Each remote host is read by a separate, short-lived local Windows PowerShell 5.1 process (`%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe`) that makes the WMI calls with packet privacy. The host name, Username, and Password are passed to that process only through its standard input, never on its command line or in a file. No PowerShell remoting or WinRM is used, nothing is installed or changed on any host, and the account that runs DataMiner is never used instead. If Windows PowerShell cannot be started or runs in a restricted mode (for example, because of AppLocker or a constrained language policy), the report shows a warning for each remote host. An address that DataMiner reports for more than one host (including the virtual IP of a Failover pair), or that is not in a standard form (for example an IPv4 address with leading zeros), is not read. Host names and addresses are not resolved, so different names or addresses for the same host are not detected. A host's values are only used when its PowerShell process completes successfully. Each host is limited to 60 seconds and all regional reads together to 10 minutes; a host that does not answer in time is stopped and reported, and the check continues. This remote read has not been validated against live remote DMAs.
