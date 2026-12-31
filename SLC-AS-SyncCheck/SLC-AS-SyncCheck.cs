/*
***********************************************
*  Copyright (c), Skyline Communications NV.  *
***********************************************

Revision History:

DATE		VERSION		AUTHOR			COMMENTS

17-10-2022	1.0.0		Skyline			Initial version
28/07/2026	1.0.1		LFR, Skyline	Parse DOMAIN\username from the Username parameter so AD users authenticate without a separate Domain param (task 303353).
										Fixed Backup domain resolution: was using Main DMA IP/ComputerName instead of Backup IP/name (task 303353).
										Renamed output to SyncCheckResult_YYYYMMDD_HHMM.txt under C:\Skyline_Data\SyncCheckResults\; timestamp uses server-local time.
										Added DEBUG line with resolved connection identity (DOMAIN\username + IP) for Main and Backup DMAs.
										Normalized parser error logging to one compact line per failure: '<msg> -> <ExceptionType>: <Message>'.
										Grouped ERRORS section by source DMA (MAIN/BACKUP -> IP ComputerName) so operators can attribute each error without inspecting the UNC path.
										Enriched ELEMENT/Service/RemoteService folder-info sections with the DMA ComputerName; unified format as "'<ComputerName>' => <IP>".
										INFO sections rewritten: section header shows FO pair "(FO Pair: 'A' <-> 'B')"; per-block separators name verb + agent + role.
										Added ComputerName to remaining section headers (Elements INFO, Service INFO, Sync Info Folder Check for Main/Backup DMA).
										GetServicesBackup duplicate-entry error mislabeled as "Main Service folder"; corrected to "Backup Service folder".
										Fixed Main/Backup ComputerName swap when SLNet responded via the Backup agent; roles now normalized using FailoverIsBackup.
										Standardized offline-partner terminology on "Backup" in operator-facing output; "Failover" now refers only to the pair/feature.
										SyncInfoDetails.GetDetailsFromFile guard now checks change.Attribute("type") (lowercase) to match the read and actual SyncInfo.xml casing.
										Added Script.ScriptVersion const and injected it into the DEBUG header so each output identifies which script version produced it.
28/12/2026	1.0.3		LFR, Skyline	Added a Swarming gate: the sync check is skipped (report + ExitFail) when Swarming is enabled or its status cannot be confirmed.
										Added a regional settings preflight (system locale, ANSI code page, time zone ID) per physical DMA host; differences are reported as warnings and the check continues.
										SLNet element/service inventories are now collected after the preflight. Automation abort/timeout exceptions are no longer swallowed.
										Remote regional settings are read by a short-lived local Windows PowerShell 5.1 helper per host (credentials via standard input only), stopped after 60 seconds.
										A run that cannot write its result file now ends with ExitFail. Malformed connected DataMinerInfo rows make the Swarming status unknown.
										Addresses reported for more than one host are no longer read.
										Loopback, unspecified, multicast, broadcast and localhost addresses are never read. A DMA whose folders cannot be retrieved now ends the run as interrupted.
										Optional SyncInfo check: a Files\SyncInfo folder confirmed absent by listing Files is reported like a missing sync file (comparison not performed), not as an interruption.
										PREFLIGHT starts with the script start time and the executing DataMiner login (Unavailable when unknown). With Swarming enabled, the gate reason is only reported in ERRORS.
										A completed check whose result file was saved attempts one information event with the saved report path, also when the report contains findings.
										A DataMinerException from that event is logged separately, without retry or explicit ExitFail, and the saved report is kept; event delivery and the final Automation status are then not guaranteed.
										Report timestamps are labeled as the executing DMA's server time.
****************************************************************************
*/

using System;
using System.Globalization;
using Skyline.Automation.Testing;
using Skyline.DataMiner.Automation;

public class Script
{
	public const string ScriptVersion = "1.0.3";

	public const string InterruptedMessage = "Sync Check was interrupted by an unexpected error; the results are incomplete.";

	public const string ReportNotWrittenMessage = "Sync Check could not write its result file to C:\\Skyline_Data\\SyncCheckResults; see the Automation log for details.";

	public void Run(Engine engine)
	{
		DateTimeOffset startedAt = DateTimeOffset.Now;
		engine.Timeout = new TimeSpan(0, 45, 0);
		ScriptData scriptdata = new ScriptData(engine);
		scriptdata.StartedAt = startedAt;
		string exitFailMessage = null;
		string savedReportPath = null;
		try
		{
			scriptdata.ExecutedBy = ReadExecutedBy(() => engine.UserLoginName, message => SafeLog(engine, message));

			string rawUser = engine.GetScriptParam("Username").Value;
			string pass = engine.GetScriptParam("Password").Value;

			// Parse supported Windows credential formats:
			//   "alice"                    -> local (domain = "")
			//   ".\alice"                  -> local (".\" stripped)
			//   "MYDOMAIN\alice"           -> NETBIOS down-level (domain = "MYDOMAIN")
			//   "alice@corp.example.com"   -> UPN, pass through as user, empty domain (SSPI resolves)
			//   malformed ("\x", "x\", "") -> fall through as-is for the file scan; the regional WMI preflight rejects them before contacting any host
			string domain = String.Empty;
			string trimmed = (rawUser ?? String.Empty).Trim();
			string user = trimmed;
			int sep = trimmed.IndexOf('\\');
			if (sep > 0 && sep < trimmed.Length - 1)
			{
				string prefix = trimmed.Substring(0, sep);
				user = trimmed.Substring(sep + 1);
				// "." is the Windows alias for the local machine — treat as local (no domain).
				if (!prefix.Equals(".", StringComparison.Ordinal))
				{
					domain = prefix;
				}
			}
			// UPN (user@domain) needs no split: WNetUseConnection/SSPI accepts the full UPN as the username with an empty domain.

			SyncCheckPreflight preflight = SyncCheckPreflight.Execute(scriptdata, domain, user, pass);
			if (!preflight.AllowsSyncCheck)
			{
				exitFailMessage = preflight.OperatorMessage;
				SafeLog(engine, "Sync Check not started: " + exitFailMessage);
			}
			else
			{
				DMSHelper2 DMS = new DMSHelper2(scriptdata, preflight.DataMinerInfoRows, domain, user, pass);

				scriptdata.SyncCheckStatus = ScriptData.StatusRunning;
				DMS.CheckFolders(scriptdata);
				scriptdata.SyncCheckStatus = ScriptData.StatusCompleted;
			}
		}
		catch (Exception e) when (AutomationControlFlow.IsControlFlow(e))
		{
			scriptdata.SyncCheckStatus = ScriptData.StatusAborted;
			SafeLog(engine, "Sync Check aborted (" + e.GetType().Name + "); results are incomplete.");
			throw;
		}
		catch (FolderRetrievalException e)
		{
			exitFailMessage = MarkInterrupted(scriptdata, e);
			SafeLog(engine, "Sync Check interrupted: " + e.Message);
		}
		catch (Exception e)
		{
			scriptdata.SyncCheckStatus = ScriptData.StatusInterrupted;
			scriptdata.AddError("SYNC CHECK INTERRUPTED: " + e.GetType().Name + ": " + e.Message + " The results are incomplete.");
			exitFailMessage = InterruptedMessage;
			SafeLog(engine, "Sync Check interrupted: " + e.GetType().Name + ": " + e.Message);
			try
			{
				engine.GenerateInformation("Exception: " + e.ToString());
			}
			catch (Exception ex) when (!AutomationControlFlow.IsControlFlow(ex))
			{
				SafeLog(engine, "Sync Check could not raise the exception information event (" + ex.GetType().Name + ").");
			}
		}
		finally
		{
			exitFailMessage = FinishReport(
				() =>
				{
					string destFolder = @"C:\Skyline_Data\SyncCheckResults\";
					Skyline.DataMiner.Net.Tools.EnsureDirectoryExists(destFolder);
					string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture);
					string reportPath = destFolder + "SyncCheckResult_" + timestamp + ".txt";
					scriptdata.Log(reportPath);
					return reportPath;
				},
				exitFailMessage,
				scriptdata.SyncCheckStatus,
				message => SafeLog(engine, message),
				out savedReportPath);
		}

		if (exitFailMessage != null)
		{
			engine.ExitFail(exitFailMessage);
		}
		else
		{
			ReportCompletion(exitFailMessage, scriptdata.SyncCheckStatus, savedReportPath, message => engine.GenerateInformation(message), message => SafeLog(engine, message));
		}
	}

	/// <summary>
	/// Writes the result file. When that fails, the run must not look successful: an already known gate, abort or interruption reason is kept,
	/// otherwise <see cref="ReportNotWrittenMessage"/> is returned as the failure reason. Details only go to the Automation log.
	/// </summary>
	/// <param name="writeReport">Writes the result file and returns the path it was saved to.</param>
	/// <param name="exitFailMessage">The already known failure reason, or null.</param>
	/// <param name="status">The Sync Check status, only used for the log line.</param>
	/// <param name="log">Receives the message when the result file cannot be written.</param>
	/// <param name="savedReportPath">The path returned by <paramref name="writeReport"/>, or null when the result file was not written.</param>
	/// <returns>The failure reason of the run, or null.</returns>
	public static string FinishReport(Func<string> writeReport, string exitFailMessage, string status, Action<string> log, out string savedReportPath)
	{
		savedReportPath = null;
		try
		{
			savedReportPath = writeReport();
			return exitFailMessage;
		}
		catch (Exception e) when (!AutomationControlFlow.IsControlFlow(e))
		{
			log("Sync Check result file could not be written (" + e.GetType().Name + ": " + e.Message + "). Sync Check status: " + status + (exitFailMessage == null ? String.Empty : " Reason: " + exitFailMessage));
			return exitFailMessage ?? ReportNotWrittenMessage;
		}
	}

	/// <summary>
	/// Attempts one information event with the saved report path, only for a completed check whose result file was saved and that does not fail,
	/// also when the report contains findings. The event does not state whether the DMAs are in sync and contains no findings, counts or credentials.
	/// A <see cref="Skyline.DataMiner.Net.Exceptions.DataMinerException"/> from the event is logged separately by type only: it is not retried,
	/// no explicit ExitFail is done and the saved report is kept. Delivery of the event and the final Automation status are then not guaranteed.
	/// </summary>
	/// <param name="exitFailMessage">The failure reason of the run, or null.</param>
	/// <param name="status">The Sync Check status.</param>
	/// <param name="savedReportPath">The path the result file was saved to, as returned by <see cref="FinishReport"/>.</param>
	/// <param name="generateInformation">Attempts the information event, typically Engine.GenerateInformation.</param>
	/// <param name="log">Receives the message when the information event cannot be generated.</param>
	/// <returns>True when the information event was attempted.</returns>
	public static bool ReportCompletion(string exitFailMessage, string status, string savedReportPath, Action<string> generateInformation, Action<string> log)
	{
		if (exitFailMessage != null || !string.Equals(status, ScriptData.StatusCompleted, StringComparison.Ordinal) || string.IsNullOrEmpty(savedReportPath))
		{
			return false;
		}

		try
		{
			generateInformation("Sync Check finished. Review the report for findings: " + savedReportPath);
		}
		catch (Skyline.DataMiner.Net.Exceptions.DataMinerException e) when (!AutomationControlFlow.IsControlFlow(e))
		{
			log("Sync Check could not generate the completion information event (" + e.GetType().Name + "); the result file was saved.");
		}

		return true;
	}

	/// <summary>
	/// Reads the DataMiner login that executes the script. Returns null (reported as Unavailable) when it is empty or cannot be read;
	/// no other identity is used instead. Automation abort/timeout exceptions are rethrown; other failures are only logged by exception type.
	/// </summary>
	/// <param name="readLoginName">Reads the login, typically Engine.UserLoginName.</param>
	/// <param name="log">Receives the message when the login cannot be read.</param>
	/// <returns>The trimmed login, or null when it is empty or cannot be read.</returns>
	public static string ReadExecutedBy(Func<string> readLoginName, Action<string> log)
	{
		try
		{
			string login = readLoginName();
			return string.IsNullOrWhiteSpace(login) ? null : login.Trim();
		}
		catch (Exception e) when (!AutomationControlFlow.IsControlFlow(e))
		{
			log("Sync Check could not read the DataMiner login that executes the script (" + e.GetType().Name + "); it is reported as " + ScriptData.Unavailable + ".");
			return null;
		}
	}

	/// <summary>
	/// Marks the run as interrupted because the folder information of a DMA could not be retrieved, and returns the stable failure reason.
	/// Only the stable, non-secret message of <paramref name="failure"/> is reported; no information event is raised.
	/// </summary>
	public static string MarkInterrupted(ScriptData scriptdata, FolderRetrievalException failure)
	{
		scriptdata.SyncCheckStatus = ScriptData.StatusInterrupted;
		scriptdata.AddError("SYNC CHECK INTERRUPTED: " + failure.Message + " The results are incomplete.");
		return InterruptedMessage;
	}

	private static void SafeLog(Engine engine, string message)
	{
		try
		{
			engine.Log(message);
		}
		catch (Exception e) when (!AutomationControlFlow.IsControlFlow(e))
		{
			// Logging is best effort and must not change the outcome of the run.
		}
	}
}

namespace Skyline.Automation.Testing
{
	using System;
	using System.Collections.Generic;
	using System.ComponentModel;
	using System.Globalization;
	using System.IO;
	using System.Linq;
	using System.Net;
	using System.Runtime.InteropServices;
	using System.Text;
	using System.Xml;
	using System.Xml.Linq;
	using Skyline.DataMiner.Automation;
	using Skyline.DataMiner.Net.Messages;

	public enum LogLevel
	{
		All = 0,
		Debug1 = 1
	}

	public class ScriptData
	{
		public const string StatusNotStarted = "NOT STARTED";
		public const string StatusSkippedSwarming = "SKIPPED - Swarming is enabled; folders were NOT checked";
		public const string StatusNotStartedSwarmingUnknown = "NOT STARTED - Swarming status could not be confirmed; folders were NOT checked";
		public const string StatusRunning = "STARTED - did not finish";
		public const string StatusCompleted = "COMPLETED";
		public const string StatusAborted = "ABORTED - results are incomplete";
		public const string StatusInterrupted = "INTERRUPTED by an unexpected exception - results are incomplete";

		/// <summary>Text reported in PREFLIGHT when a value cannot be determined.</summary>
		internal const string Unavailable = "Unavailable";

		/// <summary>Invariant server-local wall-clock format for timestamps in the report text; no offset is included.</summary>
		internal const string ReportTimestampFormat = "yyyy-MM-dd'T'HH:mm:ss";

		public Engine engine { get; set; }
		public List<string> lErrors { get; set; }
		public List<string> lDebug { get; set; }
		public List<string> lDebugCompleetParts { get; set; }
		public List<string> lPreflight { get; set; }
		public List<DMAIdentity> dmaIdentities { get; set; }
		public string SyncCheckStatus { get; set; }

		/// <summary>Gets or sets the server-local time at which the script was entered; rendered as Unavailable when not set.</summary>
		public DateTimeOffset? StartedAt { get; set; }

		/// <summary>Gets or sets the DataMiner login that executes the script (Engine.UserLoginName); rendered as Unavailable when not set.</summary>
		public string ExecutedBy { get; set; }

		public ScriptData(Engine engine)
		{
			lErrors = new List<string>();
			lDebug = new List<string>();
			lDebugCompleetParts = new List<string>();
			lPreflight = new List<string>();
			dmaIdentities = new List<DMAIdentity>();
			SyncCheckStatus = StatusNotStarted;
			this.engine = engine;
		}

		public void AddError(string sError)
		{
			lErrors.Add(sError);
		}
		public void AddDebug(string sDebug)
		{
			lDebug.Add(sDebug);
		}
		public void AddPreflight(string sPreflight)
		{
			lPreflight.Add(sPreflight);
		}
		public void AddDebugCompleetPart(string sDebugCompleetPart)
		{
			lDebugCompleetParts.Add(sDebugCompleetPart);
		}
		public class DMAIdentity
		{
			public string Role { get; set; }
			public string IP { get; set; }
			public string ComputerName { get; set; }
			public string Header
			{
				get
				{
					string ipDisp = IP ?? "LOCAL";
					string cn = string.IsNullOrEmpty(ComputerName) ? "?" : "'" + ComputerName + "'";
					return "--- " + Role + ": " + cn + " => " + ipDisp + " ---";
				}
			}
		}

		public void RegisterDMA(string role, string ip, string computerName)
		{
			dmaIdentities.Add(new DMAIdentity { Role = role, IP = ip, ComputerName = computerName });
		}

		public string GetErrorText()
		{
			if (dmaIdentities == null || dmaIdentities.Count == 0 || lErrors.Count == 0)
			{
				return GetLogging("ERRORS", lErrors.ToArray());
			}

			StringBuilder sb = new StringBuilder();
			sb.Append(GetHeader("ERRORS"));

			List<string> remaining = new List<string>(lErrors);
			bool anyPrinted = false;
			foreach (DMAIdentity id in dmaIdentities)
			{
				List<string> matched = new List<string>();
				if (!string.IsNullOrEmpty(id.IP))
				{
					string needle = @"\\" + id.IP + @"\";
					for (int i = remaining.Count - 1; i >= 0; i--)
					{
						if (remaining[i].IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
						{
							matched.Insert(0, remaining[i]);
							remaining.RemoveAt(i);
						}
					}
				}
				if (matched.Count > 0)
				{
					sb.Append(id.Header).Append(Environment.NewLine);
					sb.Append(string.Join(Environment.NewLine, matched.ToArray())).Append(Environment.NewLine);
					anyPrinted = true;
				}
			}

			if (remaining.Count > 0)
			{
				sb.Append("--- OTHER ---").Append(Environment.NewLine);
				sb.Append(string.Join(Environment.NewLine, remaining.ToArray())).Append(Environment.NewLine);
				anyPrinted = true;
			}

			if (!anyPrinted)
			{
				sb.Append("No ERRORS").Append(Environment.NewLine);
			}
			sb.Append(GetTrailer());
			return sb.ToString();
		}
		public string GetDebugText()
		{
			return GetLogging("DEBUG LOGGING", lDebug.ToArray());
		}

		public string GetPreflightText()
		{
			List<string> parts = new List<string>();
			parts.Add("Started at (server time): " + (this.StartedAt.HasValue ? this.StartedAt.Value.ToString(ReportTimestampFormat, CultureInfo.InvariantCulture) : Unavailable));
			parts.Add("Executed by: " + (string.IsNullOrWhiteSpace(this.ExecutedBy) ? Unavailable : this.ExecutedBy.Trim()));
			parts.Add("Sync Check version: " + Script.ScriptVersion);
			parts.Add("Sync Check status: " + SyncCheckStatus);
			parts.AddRange(lPreflight);
			return GetLogging("PREFLIGHT", parts.ToArray());
		}

		public void Log(string sPath)
		{
			System.IO.File.WriteAllText(sPath, GetPreflightText() + GetErrorText() + GetDebugText() + string.Join(Environment.NewLine, lDebugCompleetParts));
		}

		public static string GetHeader(string Title)
		{
			return string.Format("{0}{1}{2}{3}{1}{0}{1}", "#################################", Environment.NewLine, "####", Title);
		}
		public static string GetTrailer()
		{
			return "---------------------------------" + Environment.NewLine;
		}
		public static string GetLogging(string Title, string[] logParts)
		{
			StringBuilder sb = new StringBuilder();
			sb.Append(GetHeader(Title));
			if (logParts.Length > 0)
			{
				sb.Append(string.Join(Environment.NewLine, logParts));
			}
			else
			{
				sb.Append("No " + Title);
			}
			sb.Append(Environment.NewLine).Append(GetTrailer());
			return sb.ToString();
		}
	}

	internal class AlarmHelper
	{
		public class Alarm : IEquatable<Alarm>
		{
			public int iDataMinerID { get; set; }
			public int iElementID { get; set; }
			public string sAlarmID { get; set; }
			public string sRootAlarmID { get; set; }

			public Alarm(int iDmaId, int iEId, string sAId, string sRAId)
			{
				iDataMinerID = iDmaId;
				iElementID = iEId;
				sAlarmID = Convert.ToString(iDmaId) + "_" + sAId;
				sRootAlarmID = Convert.ToString(iDmaId) + "_" + sRAId;
			}

			public Alarm(string sDmaId, string sEId, string sAId, string sRAId)
			{
				iDataMinerID = Convert.ToInt32(sDmaId);
				iElementID = Convert.ToInt32(sEId);
				sAlarmID = sAId;
				sRootAlarmID = sRAId;
			}

			public bool Equals(Alarm compare)
			{
				if (compare == null)
					return false;

				return
					(
					object.ReferenceEquals(this.iDataMinerID, compare.iDataMinerID) ||
					this.iDataMinerID.Equals(compare.iDataMinerID)
					)
					&&
					(
					object.ReferenceEquals(this.iElementID, compare.iElementID) ||
					this.iElementID.Equals(compare.iElementID)
					)
					&&
					(
					object.ReferenceEquals(this.sAlarmID, compare.sAlarmID) ||
					this.sAlarmID != null &&
					this.sAlarmID.Equals(compare.sAlarmID)
					)
					&&
					(
					object.ReferenceEquals(this.sRootAlarmID, compare.sRootAlarmID) ||
					this.sRootAlarmID != null &&
					this.sRootAlarmID.Equals(compare.sRootAlarmID)
					);
			}

			public string GetInfo()
			{
				return string.Format("{0}/{1} with root '{2}' and id '{3}'", iDataMinerID, iElementID, sRootAlarmID, sAlarmID);
			}
		}

		public class AlarmTree
		{
			public const string NullValue = "<NULL>";
			public string sRootAlarm { get; set; }
			public int DMAID { get; set; }
			public int ELID { get; set; }
			public Alarm RootAlarm { get; set; }
			public List<Alarm> AlarmHistory { get; set; }

			public AlarmTree(string sRootAlarm, int DMAID, int ELID)
			{
				RootAlarm = null;
				AlarmHistory = new List<Alarm>();
				this.sRootAlarm = sRootAlarm;
				this.DMAID = DMAID;
				this.ELID = ELID;
			}

			public bool addAlarm(Alarm alarm)
			{
				if (alarm.iDataMinerID != DMAID || alarm.iElementID != ELID)
				{
					return false;
				}
				if (RootAlarm == null && alarm.sAlarmID.Equals(sRootAlarm))
				{
					RootAlarm = alarm;
					return true;
				}
				else if (!AlarmHistory.Contains(alarm) && sRootAlarm.Equals(alarm.sRootAlarmID))
				{
					AlarmHistory.Add(alarm);
					return true;
				}
				return false;
			}

			public string GetInfo(LogLevel Level)
			{
				if (Level == LogLevel.All)
				{
					return string.Format("Root: {0} | with {3} childalarms{1}{2}", RootAlarm == null ? NullValue : RootAlarm.GetInfo(), Environment.NewLine + "   ", string.Join(Environment.NewLine + "   ", AlarmHistory.Select(s => s.GetInfo())), AlarmHistory.Count());
				}
				else
				{
					if (RootAlarm == null)
					{
						return string.Format("Root: <NULL> sRoot: {0} with {1} childalarms", sRootAlarm, AlarmHistory.Count());
					}
					else
					{
						return string.Format("Root: {0} | with {1} childalarms", RootAlarm == null ? NullValue : RootAlarm.GetInfo(), AlarmHistory.Count());
					}
				}
			}
			public int GetChildCount() { return AlarmHistory.Count(); }
		}

		public class AlarmContainer
		{
			public Dictionary<string, AlarmTree> dictAlarmTrees { get; set; }
			int iAlarmProccesed = 0;
			public AlarmContainer() { dictAlarmTrees = new Dictionary<string, AlarmTree>(); }

			public bool ProccesAlarm(Alarm alarm)
			{
				if (!dictAlarmTrees.ContainsKey(alarm.sRootAlarmID))
				{
					dictAlarmTrees[alarm.sRootAlarmID] = new AlarmTree(alarm.sRootAlarmID, alarm.iDataMinerID, alarm.iElementID);
				}
				iAlarmProccesed++;
				return dictAlarmTrees[alarm.sRootAlarmID].addAlarm(alarm);
			}

			public void AddTree(AlarmTree alarmTree)
			{
				dictAlarmTrees[alarmTree.sRootAlarm] = alarmTree;
			}
			public void AddInfo(ScriptData scriptdata, string sTitle)
			{
				scriptdata.AddDebugCompleetPart(ScriptData.GetLogging(sTitle, dictAlarmTrees.Values.Select(s => s.GetInfo(LogLevel.Debug1)).ToArray()));
			}
			public void AddStats(ScriptData scriptdata, string sTitle)
			{

				int ChildAlarmCount = 0;
				int MaxChilds = 0;
				int RootAlarmCount = 0;
				int CountWithoutRoot = 0;
				if (dictAlarmTrees == null)
				{
					scriptdata.AddError("dictAlarmTrees is <NULL>");
					return;
				}
				int TreeAmount = dictAlarmTrees.Count();

				foreach (var tree in dictAlarmTrees.Values)
				{
					int iTreeChilds = tree.GetChildCount();
					if (iTreeChilds > MaxChilds)
					{
						MaxChilds = iTreeChilds;
					}
					ChildAlarmCount = ChildAlarmCount + iTreeChilds;
					if (tree.RootAlarm != null)
					{
						RootAlarmCount++;
					}
					else
					{
						CountWithoutRoot++;
					}
				}

				StringBuilder sb = new StringBuilder();
				sb.Append(ScriptData.GetHeader(sTitle));
				sb.Append("Total amount of processed alarms: ").Append(iAlarmProccesed).Append(Environment.NewLine);
				sb.Append("Total amount of alarms: ").Append(RootAlarmCount + ChildAlarmCount).Append(Environment.NewLine);
				sb.Append("Total amount of Trees: ").Append(TreeAmount).Append(Environment.NewLine);
				sb.Append("Total amount of Roots: ").Append(RootAlarmCount).Append(Environment.NewLine);
				sb.Append("Total amount of Trees without root: ").Append(CountWithoutRoot).Append(Environment.NewLine);
				sb.Append("Total amount Childs: ").Append(ChildAlarmCount).Append(Environment.NewLine);
				sb.Append("Max History: ").Append(MaxChilds).Append(Environment.NewLine);
				sb.Append(ScriptData.GetTrailer());

				scriptdata.AddDebugCompleetPart(sb.ToString());
			}
		}
	}

	/// <summary>
	/// This Class is used to retrieve element info from SLNet.
	/// </summary>
	internal class ElementHelper
	{
		public class ScriptElement : IEquatable<ScriptElement>
		{
			public int iDataMinerID { get; set; }
			public int iHostedDMAID { get; set; }
			public int iElementID { get; set; }
			public string ProtocolName { get; set; }
			public string Version { get; set; }
			public string Name { get; set; }
			public bool DVE { get; set; }
			public bool Service { get; set; }

			public ScriptElement(LiteServiceElementInfoEvent elService)
			{
				iDataMinerID = elService.DataMinerID;
				iHostedDMAID = elService.HostingAgentID;
				iElementID = elService.ElementID;
				ProtocolName = elService.Protocol;
				Version = elService.ProtocolVersion;
				Name = elService.Name;
				Service = true;
				if (elService.DveParentElementId == 0 && elService.DveParentDmaId == 0)
				{ DVE = false; }
				else
				{ DVE = true; }
			}
			public ScriptElement(LiteElementInfoEvent elElement)
			{
				iDataMinerID = elElement.DataMinerID;
				iHostedDMAID = elElement.HostingAgentID;
				iElementID = elElement.ElementID;
				ProtocolName = elElement.Protocol;
				Version = elElement.ProtocolVersion;
				Name = elElement.Name;
				Service = false;
				if (elElement.DveParentElementId == 0 && elElement.DveParentDmaId == 0)
				{ DVE = false; }
				else
				{ DVE = true; }
			}
			public bool Equals(ScriptElement compare)
			{
				if (compare == null)
				{
					return false;
				}
				if (iDataMinerID == compare.iDataMinerID && iElementID == compare.iElementID && ProtocolName.Equals(compare.ProtocolName) && Version.Equals(compare.Version) && Name.Equals(compare.Name))
				{
					return true;
				}
				return false;
			}
		}

		public static DMSMessage[] GetElements(bool IncludeHidden, bool IncludePaused, bool IncludeServiceElements, bool IncludeStopped, bool includeAggregator, int DMAID = -1)
		{
			var Msg = new GetLiteElementInfo { IncludeAggregatorElements = includeAggregator, IncludeHidden = IncludeHidden, IncludePaused = IncludePaused, IncludeServiceElements = IncludeServiceElements, IncludeStopped = IncludeStopped };
			if (DMAID != -1)
			{
				Msg.DataMinerID = DMAID;
			}

			var Response = Engine.SLNet.SendMessage(Msg);
			return Response;
		}

		public class ElementContainer
		{
			public Dictionary<string, ScriptElement> dictElements { get; set; }
			public ElementContainer()
			{
				dictElements = new Dictionary<string, ScriptElement>();
			}

			public void PopulateFromSLNet(ScriptData scriptdata, int DMAID = -1)
			{
				dictElements = new Dictionary<string, ScriptElement>();
				var Response = GetElements(true, true, true, true, true, DMAID);
				foreach (var msg in Response)
				{
					if (msg is LiteServiceElementInfoEvent)
					{
						var elService = msg as LiteServiceElementInfoEvent;
						dictElements[elService.DataMinerID + "/" + elService.ElementID] = new ScriptElement(elService);

					}
					else if (msg is LiteElementInfoEvent)
					{
						var elElement = msg as LiteElementInfoEvent;
						dictElements[elElement.DataMinerID + "/" + elElement.ElementID] = new ScriptElement(elElement);
					}
					else
					{
						scriptdata.AddError("PopulateFromSLNet|Could not convert DMSMessage: " + msg.GetType());
					}
				}
			}
		}
	}

	/// <summary>
	/// This Class is used to retrieve service info from SLNet.
	/// </summary>
	internal class ServiceHelper
	{
		public class ScriptService
		{
			public int iDataMinerID { get; set; }
			public int iHostedDMAID { get; set; }
			public int iServiceID { get; set; }
			public string Name { get; set; }
			public bool Enhanced { get; set; }
			public int iEnhencedDMAID { get; set; }
			public int iEnhencedELID { get; set; }
			public ScriptService(LiteServiceInfoEvent liteService)
			{
				iDataMinerID = liteService.DataMinerID;
				iHostedDMAID = liteService.HostingAgentID;
				iServiceID = liteService.ID;
				Name = liteService.Name;
				if (liteService.ServiceElement != null)
				{
					Enhanced = true;
					iEnhencedDMAID = liteService.ServiceElement.DataMinerID;
					iEnhencedELID = liteService.ServiceElement.ElementID;
				}
				else
				{
					Enhanced = false;
					iEnhencedDMAID = -1;
					iEnhencedELID = -1;
				}
			}
		}
		public static DMSMessage[] GetServices(int DMAID)
		{
			var Msg = new GetLiteServiceInfo { DataMinerID = DMAID };
			var Response = Engine.SLNet.SendMessage(Msg);
			return Response;
		}
		public static DMSMessage[] GetServices()
		{
			var Msg = new GetLiteServiceInfo();
			var response = Engine.SLNet.SendMessage(Msg);
			return response;
		}
		public class ServiceContainer
		{
			public Dictionary<string, ScriptService> dictServices { get; set; }
			public ServiceContainer()
			{
				dictServices = new Dictionary<string, ScriptService>();
			}

			public void PopulateFromSLNet(ScriptData scriptdata, int DMAID)
			{
				dictServices = new Dictionary<string, ScriptService>();
				var Response = GetServices(DMAID);
				foreach (var msg in Response)
				{
					if (msg is LiteServiceInfoEvent)
					{
						var elService = msg as LiteServiceInfoEvent;
						dictServices[elService.DataMinerID + "/" + elService.ElementID] = new ScriptService(elService);
					}
					else
					{
						scriptdata.AddError("PopulateFromSLNet|Could not convert DMSMessage: " + msg.GetType());
					}
				}
			}

			public void PopulateFromSLNet(ScriptData scriptdata)
			{
				dictServices = new Dictionary<string, ScriptService>();
				var Response = GetServices();
				foreach (var msg in Response)
				{
					if (msg is LiteServiceInfoEvent)
					{
						var elService = msg as LiteServiceInfoEvent;
						dictServices[elService.DataMinerID + "/" + elService.ElementID] = new ScriptService(elService);
					}
					else
					{
						scriptdata.AddError("PopulateFromSLNet|Could not convert DMSMessage: " + msg.GetType());
					}
				}
			}
		}
	}

	public class DMSHelper2
	{
		private Dictionary<int, DMAFolderHelper> DMAs { get; set; }
		private ServiceHelper.ServiceContainer allSLNetServices { get; set; }
		private ElementHelper.ElementContainer allSLNetElements { get; set; }

		public DMSHelper2(ScriptData scriptdata, DMSMessage[] dataMinerInfo, string domain, string username, string password, bool bSyncInfo = false)
		{
			scriptdata.AddDebug("Start Retrieving Cluster DMA's (server time): " + DateTime.Now.ToString(ScriptData.ReportTimestampFormat, CultureInfo.InvariantCulture));
			DMAs = new Dictionary<int, DMAFolderHelper>();
			var Response = dataMinerInfo;
			for (int i = 0; i < Response.Length; i++)
			{
				var InfoMsg = Response[i] as GetDataMinerInfoResponseMessage;
				if (InfoMsg.FailoverRawIPs == null || InfoMsg.FailoverRawIPs.Length == 0)
				{
					scriptdata.AddDebug(string.Format("Found DMA without Failover {0}: '{1}' => {2}", InfoMsg.ID, InfoMsg.ComputerName, InfoMsg.PrimaryIP));
					DMAs[InfoMsg.ID] = new DMAFolderHelper(InfoMsg.ID, InfoMsg.PrimaryIP, null, InfoMsg.ComputerName, null, domain, username, password, bSyncInfo);
				}
				else // Failover DMA active
				{
					var IPs = InfoMsg.FailoverRawIPs;
					if (IPs.Length == 2)
					{
						string mainName = InfoMsg.FailoverIsBackup ? InfoMsg.FailoverPartnerName : InfoMsg.ComputerName;
						string backupName = InfoMsg.FailoverIsBackup ? InfoMsg.ComputerName : InfoMsg.FailoverPartnerName;
						scriptdata.AddDebug(String.Format("Found Failover Pair {0}: Main '{1}' => {2}, Backup '{3}' => {4}", InfoMsg.ID, mainName, IPs[0], backupName, IPs[1]));
						DMAs[InfoMsg.ID] = new DMAFolderHelper(InfoMsg.ID, IPs[0], IPs[1], mainName, backupName, domain, username, password, bSyncInfo);
					}
					else
					{
						scriptdata.AddError("DMSHelper|Failed to parse failoverIPs (" + IPs.Length + ").");
					}
				}
			}
		}

		public void CheckFolders(ScriptData scriptdata)
		{
			// SLNet inventories are collected only now, after the preflight has finished.
			allSLNetServices = new ServiceHelper.ServiceContainer();
			allSLNetServices.PopulateFromSLNet(scriptdata);

			allSLNetElements = new ElementHelper.ElementContainer();
			allSLNetElements.PopulateFromSLNet(scriptdata);

			// Retrieve and compare elements/services in folders (Main/Backup) and in SLNet.
			foreach (var DMA in DMAs.Values)
			{
				DMA.RetrieveInfoFromFolders(scriptdata, allSLNetElements.dictElements, allSLNetServices.dictServices);
			}

			// Compare services from DMA's with the services in the remote service folder now all the info is retrieved from all the DMA's
			Dictionary<int, Dictionary<string, DMAFolderHelper.ServiceDetails>> dictFoundServices = new Dictionary<int, Dictionary<string, DMAFolderHelper.ServiceDetails>>();
			Dictionary<int, Dictionary<string, DMAFolderHelper.ElementDetails>> dictFoundElements = new Dictionary<int, Dictionary<string, DMAFolderHelper.ElementDetails>>();

			foreach (var DMA in DMAs.Values)
			{
				dictFoundServices[DMA.DMAID] = DMA.ServicesMain;
				dictFoundElements[DMA.DMAID] = DMA.ElementsMain;
			}

			foreach (var DMA in DMAs.Values)
			{
				DMA.CompareRemServicesWithDMAs(scriptdata, dictFoundServices);
				if (DMA.SyncInfo)
				{
					DMA.CompareSyncFileMain(scriptdata, dictFoundServices, dictFoundElements);
					DMA.CompareSyncFileBackup(scriptdata, dictFoundServices, dictFoundElements);
				}
			}


		}

		internal class DMAFolderHelper
		{
			#region Fields and Properties
			// Null in production: the optional SyncInfo parent is then listed with Directory.EnumerateFileSystemEntries; tests can inject a listing failure.
			private readonly Func<string, string, SearchOption, IEnumerable<string>> listSyncInfoParent;
			private bool ElementSync = false;
			private bool ServiceSync = false;
			public bool SyncInfo { get; set; }
			public string IP { get; set; }
			public string FailoverIP { get; set; }
			public string ComputerName { get; set; }
			public string FailoverName { get; set; }
			public int DMAID { get; set; }
			public string domain { get; set; }
			public string username { get; set; }
			public string password { get; set; }
			public string basePathMain { get; set; }
			public string basePathBackup { get; set; }
			public Dictionary<string, ElementDetails> ElementsMain { get; set; }
			public Dictionary<string, ElementDetails> ElementsBackup { get; set; }
			public Dictionary<string, ServiceDetails> ServicesMain { get; set; }
			public Dictionary<string, ServiceDetails> ServicesBackup { get; set; }
			public Dictionary<int, Dictionary<string, ServiceDetails>> dictRemoteServicesMain { get; set; }
			public Dictionary<int, Dictionary<string, ServiceDetails>> dictRemoteServicesBackup { get; set; }
			public Dictionary<string, SyncInfoDetails> dictSyncEntriesMain { get; set; }
			public Dictionary<string, SyncInfoDetails> dictSyncEntriesBackup { get; set; }
			#endregion

			public DMAFolderHelper(int iDMAID, string sIP, string sFailoverIP, string sComputerName, string sFailoverName, string domain, string username, string password, bool bSyncInfo = false, Func<string, string, SearchOption, IEnumerable<string>> listSyncInfoParent = null)
			{
				this.listSyncInfoParent = listSyncInfoParent;
				SyncInfo = bSyncInfo;
				IP = sIP;
				FailoverIP = sFailoverIP;
				DMAID = iDMAID;
				this.domain = domain;
				this.username = username;
				this.password = password;
				this.ComputerName = sComputerName;
				this.FailoverName = sFailoverName;
			}

			#region GetInfoFromFolders
			private void GetElementsMain(ScriptData scriptdata)
			{
				ElementSync = false;
				string ElementFolderPath = basePathMain + @"\Elements";
				string[] ElementPathsMain = Directory.GetDirectories(ElementFolderPath);
				ElementsMain = new Dictionary<string, ElementDetails>();
				Dictionary<string, string> dictIDs = new Dictionary<string, string>();
				Dictionary<string, string[]> dictDuplIDs = new Dictionary<string, string[]>();
				foreach (var path in ElementPathsMain)
				{
					string FolderName = path.Replace(ElementFolderPath + @"\", string.Empty);
					var element = ElementDetails.GetElementDetails(scriptdata, path + @"\Element.xml");
					if (element != null)
					{
						string sID = element.DMAID + "/" + element.ELID;
						if (!dictIDs.ContainsKey(sID))
						{
							dictIDs[sID] = FolderName;
						}
						else
						{
							if (dictDuplIDs.ContainsKey(sID))
							{
								string[] asDupFolders = new string[dictDuplIDs[sID].Length + 1];
								for (int i = 0; i < asDupFolders.Length - 1; i++)
								{
									asDupFolders[i] = dictDuplIDs[sID][i];
								}
								asDupFolders[asDupFolders.Length - 1] = FolderName;
								dictDuplIDs[sID] = asDupFolders;
							}
							else
							{
								dictDuplIDs[sID] = new string[] { FolderName, dictIDs[sID] };
							}
						}
					}

					if (element != null && FolderName != element.Name)
					{
						if (element.Name.ToLower() != FolderName.ToLower())
						{
							scriptdata.AddError("Inconsistent FolderName (" + element.Name + "): " + path);
						}
						else
						{
							scriptdata.AddError("Capitalization FolderName (" + element.Name + "): " + path);
						}
					}
					ElementsMain[FolderName] = element;
				}

				foreach (var dupl in dictDuplIDs)
				{
					scriptdata.AddError(string.Format("Duplicate Entries in Main Elements folder for ID {0}:{1}", dupl.Key, string.Join(", ", dupl.Value)));
				}
			}

			private void GetElementsBackup(ScriptData scriptdata)
			{
				ElementSync = false;
				string ElementFolderPath = basePathBackup + @"\Elements";
				string[] ElementPathsBackup = Directory.GetDirectories(ElementFolderPath);
				ElementsBackup = new Dictionary<string, ElementDetails>();
				Dictionary<string, string> dictIDs = new Dictionary<string, string>();
				Dictionary<string, string[]> dictDuplIDs = new Dictionary<string, string[]>();
				foreach (var path in ElementPathsBackup)
				{
					string FolderName = path.Replace(ElementFolderPath + @"\", string.Empty);
					var element = ElementDetails.GetElementDetails(scriptdata, path + @"\Element.xml");
					if (element != null)
					{
						string sID = element.DMAID + "/" + element.ELID;
						if (!dictIDs.ContainsKey(sID))
						{
							dictIDs[sID] = FolderName;
						}
						else
						{
							if (dictDuplIDs.ContainsKey(sID))
							{
								string[] asDupFolders = new string[dictDuplIDs[sID].Length + 1];
								for (int i = 0; i < asDupFolders.Length - 1; i++)
								{
									asDupFolders[i] = dictDuplIDs[sID][i];
								}
								asDupFolders[asDupFolders.Length - 1] = FolderName;
								dictDuplIDs[sID] = asDupFolders;
							}
							else
							{
								dictDuplIDs[sID] = new string[] { FolderName, dictIDs[sID] };
							}
						}
					}

					if (element != null && FolderName != element.Name)
					{
						if (element.Name.ToLower() != FolderName.ToLower())
						{
							scriptdata.AddError("Inconsistent FolderName (" + element.Name + "): " + path);
						}
						else
						{
							scriptdata.AddError("Capitalization FolderName (" + element.Name + "): " + path);
						}
					}
					ElementsBackup[FolderName] = element;
				}

				foreach (var dupl in dictDuplIDs)
				{
					scriptdata.AddError(string.Format("Duplicate Entries in Backup Elements folder for ID {0}:{1}", dupl.Key, string.Join(", ", dupl.Value)));
				}
			}

			private void GetServicesMain(ScriptData scriptdata)
			{
				ServiceSync = false;
				string ServiceFolderPath = basePathMain + @"\Services";
				string[] ServicePathsMain = Directory.GetDirectories(ServiceFolderPath);
				ServicesMain = new Dictionary<string, ServiceDetails>();
				Dictionary<string, string> dictIDs = new Dictionary<string, string>();
				Dictionary<string, string[]> dictDuplIDs = new Dictionary<string, string[]>();
				foreach (var path in ServicePathsMain)
				{
					string FolderName = path.Replace(ServiceFolderPath + @"\", string.Empty);
					var service = ServiceDetails.GetServiceDetails(scriptdata, path + @"\Service.xml");
					if (service != null)
					{
						string sID = service.DMAID + "/" + service.ID;
						if (!dictIDs.ContainsKey(sID))
						{
							dictIDs[sID] = FolderName;
						}
						else
						{
							if (dictDuplIDs.ContainsKey(sID))
							{
								string[] asDupFolders = new string[dictDuplIDs[sID].Length + 1];
								for (int i = 0; i < asDupFolders.Length - 1; i++)
								{
									asDupFolders[i] = dictDuplIDs[sID][i];
								}
								asDupFolders[asDupFolders.Length - 1] = FolderName;
								dictDuplIDs[sID] = asDupFolders;
							}
							else
							{
								dictDuplIDs[sID] = new string[] { FolderName, dictIDs[sID] };
							}
						}
					}

					if (service != null && FolderName != service.Name)
					{
						if (service.Name.ToLower() != FolderName.ToLower())
						{
							scriptdata.AddError("Inconsistent FolderName (" + service.Name + "): " + path);
						}
						else
						{
							scriptdata.AddError("Capitalization FolderName (" + service.Name + "): " + path);
						}
					}
					ServicesMain[FolderName] = service;
				}

				foreach (var dupl in dictDuplIDs)
				{
					scriptdata.AddError(string.Format("Duplicate Entries in Main Service folder for ID {0}:{1}", dupl.Key, string.Join(", ", dupl.Value)));
				}
			}

			private void GetServicesBackup(ScriptData scriptdata)
			{
				ServiceSync = false;
				string ServiceFolderPath = basePathBackup + @"\Services";
				string[] ServicePathsBackup = Directory.GetDirectories(ServiceFolderPath);
				ServicesBackup = new Dictionary<string, ServiceDetails>();
				Dictionary<string, string> dictIDs = new Dictionary<string, string>();
				Dictionary<string, string[]> dictDuplIDs = new Dictionary<string, string[]>();
				foreach (var path in ServicePathsBackup)
				{
					string FolderName = path.Replace(ServiceFolderPath + @"\", string.Empty);
					var service = ServiceDetails.GetServiceDetails(scriptdata, path + @"\Service.xml");
					if (service != null)
					{
						string sID = service.DMAID + "/" + service.ID;
						if (!dictIDs.ContainsKey(sID))
						{
							dictIDs[sID] = FolderName;
						}
						else
						{
							if (dictDuplIDs.ContainsKey(sID))
							{
								string[] asDupFolders = new string[dictDuplIDs[sID].Length + 1];
								for (int i = 0; i < asDupFolders.Length - 1; i++)
								{
									asDupFolders[i] = dictDuplIDs[sID][i];
								}
								asDupFolders[asDupFolders.Length - 1] = FolderName;
								dictDuplIDs[sID] = asDupFolders;
							}
							else
							{
								dictDuplIDs[sID] = new string[] { FolderName, dictIDs[sID] };
							}
						}
					}

					if (service != null && FolderName != service.Name)
					{
						if (service.Name.ToLower() != FolderName.ToLower())
						{
							scriptdata.AddError("Inconsistent FolderName (" + service.Name + "): " + path);
						}
						else
						{
							scriptdata.AddError("Capitalization FolderName (" + service.Name + "): " + path);
						}
					}
					ServicesBackup[FolderName] = service;
				}

				foreach (var dupl in dictDuplIDs)
				{
					scriptdata.AddError(string.Format("Duplicate Entries in Backup Service folder for ID {0}:{1}", dupl.Key, string.Join(", ", dupl.Value)));
				}
			}

			private void GetRemoteServicesMain(ScriptData scriptdata)
			{
				string RemoteServiceFolderPath = basePathMain + @"\RemoteServices";
				string[] asRemDMAs = Directory.GetDirectories(RemoteServiceFolderPath);
				dictRemoteServicesMain = new Dictionary<int, Dictionary<string, ServiceDetails>>();
				foreach (var RemDMA in asRemDMAs)
				{
					int iRemDMA;
					if (!Int32.TryParse(RemDMA.Replace(RemoteServiceFolderPath + @"\", string.Empty), out iRemDMA))
					{
						scriptdata.AddError("Failed to retrieve RemDMAID for (" + DMAID + "): " + RemDMA);
						continue;
					}

					Dictionary<string, ServiceDetails> dictRemServs = new Dictionary<string, ServiceDetails>();
					string[] asRemDMAServices = Directory.GetDirectories(RemDMA);
					foreach (var servPath in asRemDMAServices)
					{
						string FolderName = servPath.Replace(RemDMA + @"\", string.Empty);
						var service = ServiceDetails.GetServiceDetails(scriptdata, servPath + @"\Service.xml");
						if (service != null && FolderName != service.Name)
						{
							if (service.Name.ToLower() != FolderName.ToLower())
							{
								scriptdata.AddError("Inconsistent FolderName (" + service.Name + "): " + servPath);
							}
							else
							{
								scriptdata.AddError("Capitalization FolderName (" + service.Name + "): " + servPath);
							}
						}
						dictRemServs[FolderName] = service;
					}
					dictRemoteServicesMain[iRemDMA] = dictRemServs;
				}
			}

			private void GetRemoteServicesBackup(ScriptData scriptdata)
			{
				string RemoteServiceFolderPath = basePathBackup + @"\RemoteServices";
				string[] asRemDMAs = Directory.GetDirectories(RemoteServiceFolderPath);
				dictRemoteServicesBackup = new Dictionary<int, Dictionary<string, ServiceDetails>>();
				foreach (var RemDMA in asRemDMAs)
				{
					int iRemDMA;
					if (!Int32.TryParse(RemDMA.Replace(RemoteServiceFolderPath + @"\", string.Empty), out iRemDMA))
					{
						scriptdata.AddError("Failed to retrieve RemDMAID for (" + DMAID + "): " + RemDMA);
						continue;
					}

					Dictionary<string, ServiceDetails> dictRemServs = new Dictionary<string, ServiceDetails>();
					string[] asRemDMAServices = Directory.GetDirectories(RemDMA);
					foreach (var servPath in asRemDMAServices)
					{
						string FolderName = servPath.Replace(RemDMA + @"\", string.Empty);
						var service = ServiceDetails.GetServiceDetails(scriptdata, servPath + @"\Service.xml");
						if (service != null && FolderName != service.Name)
						{
							if (service.Name.ToLower() != FolderName.ToLower())
							{
								scriptdata.AddError("Inconsistent FolderName (" + service.Name + "): " + servPath);
							}
							else
							{
								scriptdata.AddError("Capitalization FolderName (" + service.Name + "): " + servPath);
							}
						}
						dictRemServs[FolderName] = service;
					}
					dictRemoteServicesBackup[iRemDMA] = dictRemServs;
				}
			}

			private void GetSyncFilesMain(ScriptData scriptdata)
			{
				ElementSync = false;
				string SyncFolderPath = basePathMain + @"\Files\SyncInfo";
				dictSyncEntriesMain = SyncInfoDetails.GetSyncDetails(scriptdata, SyncFolderPath + @"\{DO_NOT_REMOVE_C0E05277-A7C5-4969-904D-E2E52076400A}.xml", listSyncInfoParent);
			}

			private void GetSyncFilesBackup(ScriptData scriptdata)
			{
				ElementSync = false;
				string SyncFolderPath = basePathBackup + @"\Files\SyncInfo";
				dictSyncEntriesBackup = SyncInfoDetails.GetSyncDetails(scriptdata, SyncFolderPath + @"\{DO_NOT_REMOVE_C0E05277-A7C5-4969-904D-E2E52076400A}.xml", listSyncInfoParent);
			}
			#endregion

			#region CompareDMApair
			private void CompareElementsDMAs(ScriptData scriptdata)
			{

				List<string> MissinOnMain = new List<string>();
				List<string> FailedToParse = new List<string>();
				List<string> MissinOnBackup = new List<string>();
				List<string> NotInSync = new List<string>();
				foreach (var element in ElementsMain)
				{
					if (!ElementsBackup.ContainsKey(element.Key))
					{
						MissinOnBackup.Add(element.Key);
					}
					else if (element.Value == null || ElementsBackup[element.Key] == null)
					{
						FailedToParse.Add(element.Key);
					}
					else
					{
						string sLog;
						if (!element.Value.Equals(ElementsBackup[element.Key], out sLog))
						{
							NotInSync.Add(element.Key + ": " + sLog ?? "<Null>");
						}
					}
				}
				foreach (var element in ElementsBackup)
				{
					if (!ElementsMain.ContainsKey(element.Key))
					{
						MissinOnMain.Add(element.Key);
					}
				}


				StringBuilder sb = new StringBuilder();
				string pairSuffix = string.IsNullOrEmpty(FailoverName) ? " '" + ComputerName + "'" : " (FO Pair: '" + ComputerName + "' <-> '" + FailoverName + "')";
				sb.Append(ScriptData.GetHeader("ELEMENT FOLDER INFO FOR DMA " + DMAID + pairSuffix)).Append(Environment.NewLine);
				sb.Append("INFO: Compared based on DMAID, ELID, Name, Protocol, Version and Properties").Append(Environment.NewLine);
				if (MissinOnMain.Count() > 0 || FailedToParse.Count() > 0 || MissinOnBackup.Count() > 0 || NotInSync.Count() > 0)
				{
					if (MissinOnMain.Count() > 0)
					{
						sb.Append("------ Missing on '" + ComputerName + "' => " + IP + " (Main) ------").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, MissinOnMain)).Append(Environment.NewLine);
					}

					if (MissinOnBackup.Count() > 0)
					{
						sb.Append("------ Missing on '" + FailoverName + "' => " + FailoverIP + " (Backup) ------").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, MissinOnBackup)).Append(Environment.NewLine);
					}
					if (NotInSync.Count() > 0)
					{
						sb.Append("------ Not in Sync (on both) ------").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, NotInSync)).Append(Environment.NewLine);
					}
					if (FailedToParse.Count() > 0)
					{
						sb.Append("------ Failed to parse (on both) ------").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, FailedToParse)).Append(Environment.NewLine);
					}
				}
				else
				{
					sb.Append(IP + " And " + FailoverIP + " Are In Sync!").Append(Environment.NewLine);
					ElementSync = true;
				}

				sb.Append(ScriptData.GetTrailer());
				scriptdata.AddDebugCompleetPart(sb.ToString());
			}

			private void CompareServicesDMAs(ScriptData scriptdata)
			{
				List<string> MissinOnMain = new List<string>();
				List<string> FailedToParse = new List<string>();
				List<string> MissinOnBackup = new List<string>();
				List<string> NotInSync = new List<string>();
				foreach (var service in ServicesMain)
				{
					if (!ServicesBackup.ContainsKey(service.Key))
					{
						MissinOnBackup.Add(service.Key);
					}
					else if (service.Value == null || ServicesBackup[service.Key] == null)
					{
						FailedToParse.Add(service.Key);
					}
					else
					{
						string sLog;
						if (!service.Value.Equals(ServicesBackup[service.Key], out sLog))
						{
							NotInSync.Add(service.Key + ": " + sLog ?? "<Null>");
						}
					}
				}
				foreach (var service in ServicesBackup)
				{
					if (!ServicesMain.ContainsKey(service.Key))
					{
						MissinOnMain.Add(service.Key);
					}
				}


				StringBuilder sb = new StringBuilder();
				string pairSuffix = string.IsNullOrEmpty(FailoverName) ? " '" + ComputerName + "'" : " (FO Pair: '" + ComputerName + "' <-> '" + FailoverName + "')";
				sb.Append(ScriptData.GetHeader("Service FOLDER INFO FOR DMA " + DMAID + pairSuffix)).Append(Environment.NewLine);
				sb.Append("INFO: Compared based on DMAID, ID, Name and Properties").Append(Environment.NewLine);

				if (MissinOnMain.Count() > 0 || FailedToParse.Count() > 0 || MissinOnBackup.Count() > 0 || NotInSync.Count() > 0)
				{
					if (MissinOnMain.Count() > 0)
					{
						sb.Append("------ Missing on '" + ComputerName + "' => " + IP + " (Main) ------").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, MissinOnMain)).Append(Environment.NewLine);
					}

					if (MissinOnBackup.Count() > 0)
					{
						sb.Append("------ Missing on '" + FailoverName + "' => " + FailoverIP + " (Backup) ------").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, MissinOnBackup)).Append(Environment.NewLine);
					}
					if (NotInSync.Count() > 0)
					{
						sb.Append("------ Not in Sync (on both) ------").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, NotInSync)).Append(Environment.NewLine);
					}
					if (FailedToParse.Count() > 0)
					{
						sb.Append("------ Failed to parse (on both) ------").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, FailedToParse)).Append(Environment.NewLine);
					}
				}
				else
				{
					sb.Append(IP + " And " + FailoverIP + " Are In Sync!").Append(Environment.NewLine);
					ServiceSync = true;
				}
				sb.Append(ScriptData.GetTrailer());
				scriptdata.AddDebugCompleetPart(sb.ToString());
			}

			private void CompareElementsWithSLNet(ScriptData scriptdata, Dictionary<string, ElementHelper.ScriptElement> allElements)
			{
				//Compare with Main (this will only be checked if folders are in sync)
				List<string> lNotInSLNet = new List<string>();
				List<string> lNotInFolder = new List<string>();
				List<string> lNotInSync = new List<string>();

				// A folder whose Element.xml is missing or malformed is kept with a null value: it is a finding, it cannot be compared.
				List<string> lFailedToParse = ElementsMain.Where(f => f.Value == null).Select(f => f.Key).ToList();
				List<string> lNotComparable = new List<string>();

				foreach (var SLNetEl in allElements.Values)
				{
					if (SLNetEl.iHostedDMAID != DMAID)
					{ continue; }

					if (SLNetEl.DVE)//For now DVE's are ignored
					{ continue; }

					ElementDetails byName;
					if (ElementsMain.TryGetValue(SLNetEl.Name, out byName))
					{
						if (byName == null)
						{
							continue; // Already reported under "Failed to parse".
						}

						string sLog;
						if (!byName.Equals(SLNetEl, out sLog))
						{
							lNotInSync.Add(SLNetEl.Name + ": " + sLog ?? "<Null>");
						}
					}
					else //LOOK BY ID
					{
						bool found = false;
						foreach (var FolderEl in ElementsMain)
						{
							if (FolderEl.Value == null)
							{
								continue;
							}

							if (FolderEl.Value.DMAID == SLNetEl.iDataMinerID && FolderEl.Value.ELID == SLNetEl.iElementID)
							{
								string sLog;
								if (!FolderEl.Value.Equals(SLNetEl, out sLog))
								{
									lNotInSync.Add(SLNetEl.Name + ": " + sLog ?? "<Null>");
								}
								found = true;
								break;
							}
						}
						if (!found)
						{
							// An unparsed folder could hold this element under another name, so it is not proven missing.
							if (lFailedToParse.Count > 0)
							{
								lNotComparable.Add(SLNetEl.Name);
							}
							else
							{
								lNotInFolder.Add(SLNetEl.Name);
							}
						}
					}
				}
				foreach (var FolderEl in ElementsMain)
				{
					if (FolderEl.Value == null || allElements.ContainsKey(FolderEl.Value.DMAID + "/" + FolderEl.Value.ELID))
					{
						continue;
					}
					lNotInSLNet.Add(FolderEl.Key);
				}

				StringBuilder sb = new StringBuilder();
				sb.Append(ScriptData.GetHeader("Elements INFO FOR DMA " + DMAID + " '" + ComputerName + "'")).Append(Environment.NewLine);
				sb.Append("INFO: Compared based on DMAID, ID, protocol, version and Name").Append(Environment.NewLine);

				if (lNotInSLNet.Count() > 0 || lNotInFolder.Count() > 0 || lNotInSync.Count() > 0 || lFailedToParse.Count() > 0 || lNotComparable.Count() > 0)
				{
					if (lNotInFolder.Count() > 0)
					{
						sb.Append("Missing in Folder: ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lNotInFolder)).Append(Environment.NewLine);
					}
					if (lNotInSLNet.Count() > 0)
					{
						sb.Append("Missing in SLNet: ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lNotInSLNet)).Append(Environment.NewLine);
					}
					if (lNotInSync.Count() > 0)
					{
						sb.Append("Not in Sync: ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lNotInSync)).Append(Environment.NewLine);
					}

					AppendUnparsedSections(sb, lFailedToParse, lNotComparable);
				}
				else
				{
					sb.Append("SLNet And Folder Structure Are In Sync!").Append(Environment.NewLine);
					ServiceSync = true;
				}
				sb.Append(ScriptData.GetTrailer());
				scriptdata.AddDebugCompleetPart(sb.ToString());

			}

			private void CompareServiceWithSLNet(ScriptData scriptdata, Dictionary<string, ServiceHelper.ScriptService> allServices)
			{
				//Compare with Main (this will only be checked if folders are in sync)
				List<string> lNotInSLNet = new List<string>();
				List<string> lNotInFolder = new List<string>();
				List<string> lNotInSync = new List<string>();

				// A folder whose Service.xml is missing or malformed is kept with a null value: it is a finding, it cannot be compared.
				List<string> lFailedToParse = ServicesMain.Where(f => f.Value == null).Select(f => f.Key).ToList();
				List<string> lNotComparable = new List<string>();

				foreach (var SLNetServ in allServices.Values)
				{
					if (SLNetServ.iHostedDMAID != DMAID)
					{
						continue;
					}

					ServiceDetails byName;
					if (ServicesMain.TryGetValue(SLNetServ.Name, out byName))
					{
						if (byName == null)
						{
							continue; // Already reported under "Failed to parse".
						}

						string sLog;
						if (!byName.Equals(SLNetServ, out sLog))
						{
							lNotInSync.Add(SLNetServ.Name + ": " + sLog ?? "<Null>");
						}
					}
					else //LOOK BY ID
					{
						bool found = false;
						foreach (var FolderServ in ServicesMain)
						{
							if (FolderServ.Value == null)
							{
								continue;
							}

							if (FolderServ.Value.DMAID == SLNetServ.iDataMinerID && FolderServ.Value.ID == SLNetServ.iServiceID)
							{
								string sLog;
								if (!FolderServ.Value.Equals(SLNetServ, out sLog))
								{
									lNotInSync.Add(SLNetServ.Name + ": " + sLog ?? "<Null>");
								}
								found = true;
								break;
							}
						}
						if (!found)
						{
							// An unparsed folder could hold this service under another name, so it is not proven missing.
							if (lFailedToParse.Count > 0)
							{
								lNotComparable.Add(SLNetServ.Name);
							}
							else
							{
								lNotInFolder.Add(SLNetServ.Name);
							}
						}
					}
				}
				foreach (var FolderServ in ServicesMain)
				{
					if (FolderServ.Value == null || allServices.ContainsKey(FolderServ.Value.DMAID + "/" + FolderServ.Value.ID))
					{
						continue;
					}
					lNotInSLNet.Add(FolderServ.Key);
				}

				StringBuilder sb = new StringBuilder();
				sb.Append(ScriptData.GetHeader("Service INFO FOR DMA " + DMAID + " '" + ComputerName + "'")).Append(Environment.NewLine);
				sb.Append("INFO: Compared based on DMAID, ID, protocol, version and Name").Append(Environment.NewLine);

				if (lNotInSLNet.Count() > 0 || lNotInFolder.Count() > 0 || lNotInSync.Count() > 0 || lFailedToParse.Count() > 0 || lNotComparable.Count() > 0)
				{
					if (lNotInFolder.Count() > 0)
					{
						sb.Append("Missing in Folder: ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lNotInFolder)).Append(Environment.NewLine);
					}
					if (lNotInSLNet.Count() > 0)
					{
						sb.Append("Missing in SLNet: ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lNotInSLNet)).Append(Environment.NewLine);
					}
					if (lNotInSync.Count() > 0)
					{
						sb.Append("Not in Sync: ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lNotInSync)).Append(Environment.NewLine);
					}

					AppendUnparsedSections(sb, lFailedToParse, lNotComparable);
				}
				else
				{
					sb.Append("SLNet And Folder Structure Are In Sync!").Append(Environment.NewLine);
					ServiceSync = true;
				}
				sb.Append(ScriptData.GetTrailer());
				scriptdata.AddDebugCompleetPart(sb.ToString());
			}

			private static void AppendUnparsedSections(StringBuilder sb, List<string> lFailedToParse, List<string> lNotComparable)
			{
				if (lFailedToParse.Count > 0)
				{
					sb.Append("Failed to parse: ").Append(Environment.NewLine);
					sb.Append(string.Join(Environment.NewLine, lFailedToParse)).Append(Environment.NewLine);
				}

				if (lNotComparable.Count > 0)
				{
					sb.Append("No match among parsed folders (not comparable, a folder that failed to parse may hold it): ").Append(Environment.NewLine);
					sb.Append(string.Join(Environment.NewLine, lNotComparable)).Append(Environment.NewLine);
				}
			}

			private void CompareRemoteServices(ScriptData scriptdata)
			{
				List<string> lMissingOnMain = new List<string>();
				List<string> lFailedToParse = new List<string>();
				List<string> lMissingOnBackup = new List<string>();
				List<string> lMissingDMAOnMain = new List<string>();
				List<string> lMissingDMAOnBackup = new List<string>();
				List<string> lNotInSync = new List<string>();

				foreach (var DMA in dictRemoteServicesBackup)
				{
					if (dictRemoteServicesMain.ContainsKey(DMA.Key))
					{
						foreach (var service in DMA.Value)
						{
							if (!dictRemoteServicesMain[DMA.Key].ContainsKey(service.Key))
							{
								lMissingOnMain.Add(DMA.Key + ": " + service.Key);
							}
							else if (service.Value == null || dictRemoteServicesMain[DMA.Key][service.Key] == null)
							{
								lFailedToParse.Add(DMA.Key + ": " + service.Key);
							}
							else
							{
								string sLog;
								if (!service.Value.Equals(dictRemoteServicesMain[DMA.Key][service.Key], out sLog))
								{
									lNotInSync.Add(DMA.Key + ": " + service.Key + ": " + sLog ?? "<Null>");
								}
							}
						}
					}
					else
					{
						lMissingDMAOnMain.Add(DMA.Key.ToString());
					}
				}
				foreach (var DMA in dictRemoteServicesMain)
				{
					if (dictRemoteServicesBackup.ContainsKey(DMA.Key))
					{
						foreach (var service in DMA.Value)
						{
							if (!dictRemoteServicesBackup[DMA.Key].ContainsKey(service.Key))
							{
								lMissingOnBackup.Add(DMA.Key + ": " + service.Key);
							}
						}
					}
					else
					{
						lMissingDMAOnBackup.Add(DMA.Key.ToString());
					}
				}

				StringBuilder sb = new StringBuilder();
				string pairSuffix = string.IsNullOrEmpty(FailoverName) ? " '" + ComputerName + "'" : " (FO Pair: '" + ComputerName + "' <-> '" + FailoverName + "')";
				sb.Append(ScriptData.GetHeader("Remote Service Folder Check for DMA " + DMAID + pairSuffix)).Append(Environment.NewLine);
				sb.Append("INFO: MAKE SURE MAIN AND BACKUP ARE IN SYNC FIRST!").Append(Environment.NewLine);

				if (lMissingOnMain.Count() > 0 || lFailedToParse.Count() > 0 || lMissingOnBackup.Count() > 0 || lMissingDMAOnMain.Count() > 0 || lMissingDMAOnBackup.Count() > 0 || lNotInSync.Count() > 0)
				{
					if (lMissingDMAOnMain.Count() > 0 || lMissingOnMain.Count() > 0)
					{
						sb.Append("------ Missing on '" + ComputerName + "' => " + IP + " (Main) ------").Append(Environment.NewLine);
						if (lMissingDMAOnMain.Count() > 0)
						{
							sb.Append("Missing DMA: ").Append(Environment.NewLine);
							sb.Append(string.Join(Environment.NewLine, lMissingDMAOnMain)).Append(Environment.NewLine);
						}

						if (lMissingOnMain.Count() > 0)
						{
							sb.Append("Missing services: ").Append(Environment.NewLine);
							sb.Append(string.Join(Environment.NewLine, lMissingOnMain)).Append(Environment.NewLine);
						}
					}

					if (lMissingDMAOnBackup.Count() > 0 || lMissingOnBackup.Count() > 0)
					{
						sb.Append("------ Missing on '" + FailoverName + "' => " + FailoverIP + " (Backup) ------").Append(Environment.NewLine);
						if (lMissingDMAOnBackup.Count() > 0)
						{
							sb.Append("Missing DMA: ").Append(Environment.NewLine);
							sb.Append(string.Join(Environment.NewLine, lMissingDMAOnBackup)).Append(Environment.NewLine);
						}

						if (lMissingOnBackup.Count() > 0)
						{
							sb.Append("Missing services: ").Append(Environment.NewLine);
							sb.Append(string.Join(Environment.NewLine, lMissingOnBackup)).Append(Environment.NewLine);
						}
					}

					if (lFailedToParse.Count() > 0)
					{
						sb.Append("------ Failed to parse (on both) ------").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lFailedToParse)).Append(Environment.NewLine);
					}

					if (lNotInSync.Count() > 0)
					{
						sb.Append("------ Not in Sync (on both) ------").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lNotInSync)).Append(Environment.NewLine);
					}
				}
				else
				{
					sb.Append("The remote services for DMA " + DMAID + " are in Sync!").Append(Environment.NewLine);
				}
				sb.Append(ScriptData.GetTrailer());
				scriptdata.AddDebugCompleetPart(sb.ToString());
			}
			#endregion

			#region CompareCluster
			public void CompareRemServicesWithDMAs(ScriptData scriptdata, Dictionary<int, Dictionary<string, ServiceDetails>> dictFoundServices)
			{
				List<string> lMissingOnRemFolder = new List<string>();
				List<string> lFailedToParse = new List<string>();
				List<string> lMissingOnDMA = new List<string>();
				List<string> lMissingDMAOnRemFolder = new List<string>();
				List<string> lMissingDMA = new List<string>();
				List<string> lNotInSync = new List<string>();
				bool RemFolderContainsOwn = false;

				foreach (var DMA in dictFoundServices)
				{
					if (dictRemoteServicesMain.ContainsKey(DMA.Key) && DMA.Key != DMAID)
					{
						foreach (var service in DMA.Value)
						{
							if (!dictRemoteServicesMain[DMA.Key].ContainsKey(service.Key))
							{
								lMissingOnRemFolder.Add(DMA.Key + ": " + service.Key);
							}
							else if (service.Value == null || dictRemoteServicesMain[DMA.Key][service.Key] == null)
							{
								lFailedToParse.Add(DMA.Key + ": " + service.Key);
							}
							else
							{
								string sLog;
								if (!service.Value.Equals(dictRemoteServicesMain[DMA.Key][service.Key], out sLog))
								{
									lNotInSync.Add(service.Key + ": " + sLog ?? "<Null>");
								}
							}
						}
					}
					else if (DMA.Key != DMAID && DMA.Value != null && DMA.Value.Count() > 0)
					{
						lMissingDMAOnRemFolder.Add(DMA.Key.ToString());
					}
				}
				foreach (var DMA in dictRemoteServicesMain)
				{
					if (DMA.Key == DMAID)
					{
						RemFolderContainsOwn = true;
					}
					else if (dictFoundServices.ContainsKey(DMA.Key))
					{
						foreach (var service in DMA.Value)
						{
							if (!dictFoundServices[DMA.Key].ContainsKey(service.Key))
							{
								lMissingOnDMA.Add(DMA.Key + ": " + service.Key);
							}
						}
					}
					else
					{
						lMissingDMA.Add(DMA.Key.ToString());
					}
				}

				StringBuilder sb = new StringBuilder();
				sb.Append(ScriptData.GetHeader("Remote Service Folder Check for DMA " + DMAID + " '" + ComputerName + "'" + " with other DMAs")).Append(Environment.NewLine);
				sb.Append("INFO: MAKE SURE MAIN AND BACKUP ARE IN SYNC FIRST!").Append(Environment.NewLine);

				if (RemFolderContainsOwn)
				{
					sb.Append("Remote service folder contains its own DMA ").Append(DMAID).Append(Environment.NewLine);
				}

				if (lMissingOnRemFolder.Count() > 0 || lFailedToParse.Count() > 0 || lMissingOnDMA.Count() > 0 || lMissingDMAOnRemFolder.Count() > 0 || lMissingDMA.Count() > 0 || lNotInSync.Count() > 0)
				{
					if (lMissingDMAOnRemFolder.Count() > 0)
					{
						sb.Append("Missing DMA in remote service folder: ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lMissingDMAOnRemFolder)).Append(Environment.NewLine);
					}

					if (lMissingDMA.Count() > 0)
					{
						sb.Append("Missing DMA: ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lMissingDMA)).Append(Environment.NewLine);
					}

					if (lMissingOnRemFolder.Count() > 0)
					{
						sb.Append("Missing services in remote service folder: ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lMissingOnRemFolder)).Append(Environment.NewLine);
					}

					if (lMissingOnDMA.Count() > 0)
					{
						sb.Append("Orphaned remote-service references (source service no longer exists): ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lMissingOnDMA)).Append(Environment.NewLine);
					}

					if (lFailedToParse.Count() > 0)
					{
						sb.Append("Failed to parse: ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lFailedToParse)).Append(Environment.NewLine);
					}

					if (lNotInSync.Count() > 0)
					{
						sb.Append("Failed to parse: ").Append(Environment.NewLine);
						sb.Append(string.Join(Environment.NewLine, lNotInSync)).Append(Environment.NewLine);
					}
				}
				else
				{
					sb.Append("The remote services for DMA " + DMAID + " are in Sync!").Append(Environment.NewLine);
				}
				sb.Append(ScriptData.GetTrailer());
				scriptdata.AddDebugCompleetPart(sb.ToString());
			}

			public void CompareSyncFileMain(ScriptData scriptdata, Dictionary<int, Dictionary<string, ServiceDetails>> dictFoundServices, Dictionary<int, Dictionary<string, ElementDetails>> dictFoundElements)
			{
				StringBuilder sb = new StringBuilder();
				sb.Append(ScriptData.GetHeader("Sync Info Folder Check for Main DMA " + DMAID + " '" + ComputerName + "' with other DMAs")).Append(Environment.NewLine);
				sb.Append("INFO: Don't make changes to the sync document unless you know how!").Append(Environment.NewLine);

				if (dictSyncEntriesMain == null)
				{
					AppendSyncComparisonNotPerformed(scriptdata, sb, "Main");
					return;
				}

				HashSet<string> hsFilesChecked = new HashSet<string>();

				foreach (var DMAServices in dictFoundServices.Values)
				{
					foreach (var service in DMAServices)
					{
						string sServiceFile = @"C:\Skyline DataMiner\Services\" + service.Key + @"\Service.xml";
						if (dictSyncEntriesMain.ContainsKey(sServiceFile))
						{
							hsFilesChecked.Add(sServiceFile);
						}
						else
						{
							sb.Append("Missing entry from sync file: ").Append(sServiceFile).Append(Environment.NewLine);
						}
					}
				}

				foreach (var DMAElements in dictFoundElements.Values)
				{
					foreach (var element in DMAElements)
					{
						string sElementFile1 = @"C:\Skyline DataMiner\Elements\" + element.Key + @"\Element.xml";
						string sElementFile2 = @"C:\Skyline DataMiner\Elements\" + element.Key + @"\ElementData.xml";
						string sElementFile3 = @"C:\Skyline DataMiner\Elements\" + element.Key + @"\Description.xml";

						if (dictSyncEntriesMain.ContainsKey(sElementFile1))
						{
							hsFilesChecked.Add(sElementFile1);
						}
						else
						{
							sb.Append("Missing entry from sync file: ").Append(sElementFile1).Append(Environment.NewLine);
						}

						if (dictSyncEntriesMain.ContainsKey(sElementFile2))
						{
							hsFilesChecked.Add(sElementFile2);
						}
						else
						{
							sb.Append("Missing entry from sync file: ").Append(sElementFile2).Append(Environment.NewLine);
						}

						if (dictSyncEntriesMain.ContainsKey(sElementFile3))
						{
							hsFilesChecked.Add(sElementFile3);
						}
						else
						{
							sb.Append("Missing entry from sync file: ").Append(sElementFile3).Append(Environment.NewLine);
						}
					}
				}

				int iCorrelationRulesNotChecked = 0;
				int iDocumentsNotChecked = 0;
				int iProtocolsNotChecked = 0;
				int iScriptsNotChecked = 0;
				int iUsersNotChecked = 0;
				int iViewsNotChecked = 0;
				int iWebPagesNotChecked = 0;
				int iOtherNotChecked = 0;
				foreach (var syncFile in dictSyncEntriesMain.Values)
				{
					if (hsFilesChecked.Contains(syncFile.file))
					{
						continue;
					}

					if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Services\"))
					{
						sb.Append("Missing service: ").Append(syncFile.file).Append(Environment.NewLine);
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Elements\"))
					{
						sb.Append("Missing element: ").Append(syncFile.file).Append(Environment.NewLine);
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Correlation\"))
					{
						iCorrelationRulesNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Documents\"))
					{
						iDocumentsNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Protocols\"))
					{
						iProtocolsNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Scripts\"))
					{
						iScriptsNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Users\"))
					{
						iUsersNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Views\"))
					{
						iViewsNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\WebPages\"))
					{
						iWebPagesNotChecked++;
					}
					else
					{
						iOtherNotChecked++;
					}
				}
				sb.Append("Not checked Correlation: ").Append(iCorrelationRulesNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Documents: ").Append(iDocumentsNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Protocols: ").Append(iProtocolsNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Scripts: ").Append(iScriptsNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Users: ").Append(iUsersNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Views: ").Append(iViewsNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked WebPages: ").Append(iWebPagesNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Other: ").Append(iOtherNotChecked).Append(Environment.NewLine);
				sb.Append(ScriptData.GetTrailer());
				scriptdata.AddDebugCompleetPart(sb.ToString());
			}

			public void CompareSyncFileBackup(ScriptData scriptdata, Dictionary<int, Dictionary<string, ServiceDetails>> dictFoundServices, Dictionary<int, Dictionary<string, ElementDetails>> dictFoundElements)
			{
				if (FailoverIP == null)
				{
					return; // No Failover partner, so there is no Backup sync file to compare.
				}

				StringBuilder sb = new StringBuilder();
				sb.Append(ScriptData.GetHeader("Sync Info Folder Check for Backup DMA " + DMAID + " '" + FailoverName + "' with other DMAs")).Append(Environment.NewLine);
				sb.Append("INFO: Don't make changes to the sync document unless you know how!").Append(Environment.NewLine);

				if (dictSyncEntriesBackup == null)
				{
					AppendSyncComparisonNotPerformed(scriptdata, sb, "Backup");
					return;
				}

				HashSet<string> hsFilesChecked = new HashSet<string>();

				foreach (var DMAServices in dictFoundServices.Values)
				{
					foreach (var service in DMAServices)
					{
						string sServiceFile = @"C:\Skyline DataMiner\Services\" + service.Key + @"\Service.xml";
						if (dictSyncEntriesBackup.ContainsKey(sServiceFile))
						{
							hsFilesChecked.Add(sServiceFile);
						}
						else
						{
							sb.Append("Missing entry from sync file: ").Append(sServiceFile).Append(Environment.NewLine);
						}
					}
				}

				foreach (var DMAElements in dictFoundElements.Values)
				{
					foreach (var element in DMAElements)
					{
						string sElementFile1 = @"C:\Skyline DataMiner\Elements\" + element.Key + @"\Element.xml";
						string sElementFile2 = @"C:\Skyline DataMiner\Elements\" + element.Key + @"\ElementData.xml";
						string sElementFile3 = @"C:\Skyline DataMiner\Elements\" + element.Key + @"\Description.xml";

						if (dictSyncEntriesBackup.ContainsKey(sElementFile1))
						{
							hsFilesChecked.Add(sElementFile1);
						}
						else
						{
							sb.Append("Missing entry from sync file: ").Append(sElementFile1).Append(Environment.NewLine);
						}

						if (dictSyncEntriesBackup.ContainsKey(sElementFile2))
						{
							hsFilesChecked.Add(sElementFile2);
						}
						else
						{
							sb.Append("Missing entry from sync file: ").Append(sElementFile2).Append(Environment.NewLine);
						}

						if (dictSyncEntriesBackup.ContainsKey(sElementFile3))
						{
							hsFilesChecked.Add(sElementFile3);
						}
						else
						{
							sb.Append("Missing entry from sync file: ").Append(sElementFile3).Append(Environment.NewLine);
						}
					}
				}

				int iCorrelationRulesNotChecked = 0;
				int iDocumentsNotChecked = 0;
				int iProtocolsNotChecked = 0;
				int iScriptsNotChecked = 0;
				int iUsersNotChecked = 0;
				int iViewsNotChecked = 0;
				int iWebPagesNotChecked = 0;
				int iOtherNotChecked = 0;
				foreach (var syncFile in dictSyncEntriesBackup.Values)
				{
					if (hsFilesChecked.Contains(syncFile.file))
					{
						continue;
					}

					if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Services\"))
					{
						sb.Append("Missing service: ").Append(syncFile.file).Append(Environment.NewLine);
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Elements\"))
					{
						sb.Append("Missing element: ").Append(syncFile.file).Append(Environment.NewLine);
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Correlation\"))
					{
						iCorrelationRulesNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Documents\"))
					{
						iDocumentsNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Protocols\"))
					{
						iProtocolsNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Scripts\"))
					{
						iScriptsNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Users\"))
					{
						iUsersNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\Views\"))
					{
						iViewsNotChecked++;
					}
					else if (syncFile.file.StartsWith(@"C:\Skyline DataMiner\WebPages\"))
					{
						iWebPagesNotChecked++;
					}
					else
					{
						iOtherNotChecked++;
					}
				}
				sb.Append("Not checked Correlation: ").Append(iCorrelationRulesNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Documents: ").Append(iDocumentsNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Protocols: ").Append(iProtocolsNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Scripts: ").Append(iScriptsNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Users: ").Append(iUsersNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Views: ").Append(iViewsNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked WebPages: ").Append(iWebPagesNotChecked).Append(Environment.NewLine);
				sb.Append("Not checked Other: ").Append(iOtherNotChecked).Append(Environment.NewLine);
				sb.Append(ScriptData.GetTrailer());
				scriptdata.AddDebugCompleetPart(sb.ToString());
			}

			private static void AppendSyncComparisonNotPerformed(ScriptData scriptdata, StringBuilder sb, string side)
			{
				sb.Append("SYNC INFO COMPARISON NOT PERFORMED for the " + side + " DMA: its sync file is missing or could not be parsed (see the 'Failed to parse SyncInfo' error). Only this comparison was skipped.").Append(Environment.NewLine);
				sb.Append(ScriptData.GetTrailer());
				scriptdata.AddDebugCompleetPart(sb.ToString());
			}
			#endregion

			public void RetrieveInfoFromFolders(ScriptData scriptdata, Dictionary<string, ElementHelper.ScriptElement> dictAllElements, Dictionary<string, ServiceHelper.ScriptService> dictAllServices)
			{
				try
				{
					#region Main
					basePathMain = (IP == null) ? @"C:\Skyline DataMiner" : @"\\" + IP + @"\c$\Skyline DataMiner";

					if (IP == null)

					{
						scriptdata.RegisterDMA("MAIN", null, ComputerName);
						GetElementsMain(scriptdata);
						GetServicesMain(scriptdata);
						GetRemoteServicesMain(scriptdata);
						if (SyncInfo)
						{
							GetSyncFilesMain(scriptdata);
						}
					}
					else
					{
						string MainDomain = domain;
						if (domain == "localuser" || domain == "" || domain == null)
						{
							try
							{
								MainDomain = Dns.GetHostEntry(IP).HostName;
							}
							catch (System.Net.Sockets.SocketException)
							{
								MainDomain = ComputerName;
							}
						}
						scriptdata.AddDebug("Connecting to MAIN: " + IP + " as " + MainDomain + @"\" + username);
						scriptdata.RegisterDMA("MAIN", IP, ComputerName);
						using (NetworkShareAccesser.Access(IP, MainDomain, username, password))
						{
							GetElementsMain(scriptdata);
							GetServicesMain(scriptdata);
							GetRemoteServicesMain(scriptdata);
							if (SyncInfo)
							{
								GetSyncFilesMain(scriptdata);
							}
						}
					}
					#endregion

					#region Failover
					if (FailoverIP != null)
					{
						basePathBackup = @"\\" + FailoverIP + @"\c$\Skyline DataMiner";

						string FailoverDomain = domain;
						if (domain == "localuser" || domain == "" || domain == null)
						{
							try
							{
								FailoverDomain = Dns.GetHostEntry(FailoverIP).HostName;
							}
							catch (System.Net.Sockets.SocketException)
							{
								FailoverDomain = FailoverName;
							}
						}
						scriptdata.AddDebug("Connecting to BACKUP: " + FailoverIP + " as " + FailoverDomain + @"\" + username);
						scriptdata.RegisterDMA("BACKUP", FailoverIP, FailoverName);
						using (NetworkShareAccesser.Access(FailoverIP, FailoverDomain, username, password))
						{
							GetElementsBackup(scriptdata);
							GetServicesBackup(scriptdata);
							GetRemoteServicesBackup(scriptdata);
							if (SyncInfo)
							{
								GetSyncFilesBackup(scriptdata);
							}
						}
					}
					#endregion

					#region Compare
					if (ElementsMain != null && ElementsBackup != null)
					{
						CompareElementsDMAs(scriptdata);
					}
					if (ServicesMain != null && ServicesBackup != null)
					{
						CompareServicesDMAs(scriptdata);
					}
					if (dictRemoteServicesMain != null && dictRemoteServicesBackup != null)
					{
						CompareRemoteServices(scriptdata);
					}
					if ((ElementSync && ServiceSync) || FailoverIP == null)
					{
						CompareElementsWithSLNet(scriptdata, dictAllElements);
						CompareServiceWithSLNet(scriptdata, dictAllServices);
					}
					#endregion
				}
				catch (Exception e) when (!AutomationControlFlow.IsControlFlow(e))
				{
					throw FolderRetrievalException.FromFailure(scriptdata, DMAID, e);
				}
			}

			/// <summary>
			/// Only malformed XML (<see cref="XmlException"/>) and a file that is observed to be absent (<see cref="FileNotFoundException"/>) are findings about
			/// the folder content; they are reported as "Failed to parse" as before. Any other load failure (sharing violation, access denied, network or other I/O error)
			/// means the file could not be read, so it must not be forgiven as a finding: it is recorded and rethrown, and RetrieveInfoFromFolders ends the run as interrupted.
			/// The only other finding is the optional SyncInfo folder when it is confirmed absent; see <see cref="LoadFolderXml"/>.
			/// </summary>
			private static bool IsFolderContentFinding(Exception e)
			{
				return e is XmlException || e is FileNotFoundException;
			}

			private static void RecordUnreadable(ScriptData scriptData, string kind, string sPath, Exception e)
			{
				scriptData.AddError("Could not read " + kind + " for " + sPath + " -> " + e.GetType().Name + "; the folders of this DMA cannot be compared.");
			}

			/// <summary>Loads one XML file from a DMA folder; see <see cref="IsFolderContentFinding"/> for which failures are findings.</summary>
			/// <param name="scriptData">Receives the finding or read error.</param>
			/// <param name="kind">Kind of file, used in the messages.</param>
			/// <param name="sPath">Path of the file.</param>
			/// <param name="optionalFolder">Only for an optional file: the folder holding it. When reading the file reports that a folder is missing,
			/// the run is not interrupted only if listing the parent of this folder succeeds and shows no entry with its name.</param>
			/// <param name="listOptionalFolderParent">Only for tests: replaces the listing of the parent of <paramref name="optionalFolder"/>; null in production.</param>
			/// <returns>The document, or null when the failure is a finding.</returns>
			private static XDocument LoadFolderXml(ScriptData scriptData, string kind, string sPath, string optionalFolder = null, Func<string, string, SearchOption, IEnumerable<string>> listOptionalFolderParent = null)
			{
				try
				{
					return XDocument.Load(sPath);
				}
				catch (Exception e) when (IsFolderContentFinding(e))
				{
					RecordParseFinding(scriptData, kind, sPath, e);
					return null;
				}
				catch (DirectoryNotFoundException e) when (optionalFolder != null)
				{
					string reason = GetReasonFolderNotConfirmedAbsent(optionalFolder, listOptionalFolderParent);
					if (reason == null)
					{
						RecordParseFinding(scriptData, kind, sPath, e);
						return null;
					}

					scriptData.AddError("Could not confirm that the optional folder " + optionalFolder + " is absent: " + reason + ".");
					RecordUnreadable(scriptData, kind, sPath, e);
					throw;
				}
				catch (Exception e) when (!AutomationControlFlow.IsControlFlow(e))
				{
					RecordUnreadable(scriptData, kind, sPath, e);
					throw;
				}
			}

			private static void RecordParseFinding(ScriptData scriptData, string kind, string sPath, Exception e)
			{
				scriptData.AddError("Failed to parse " + kind + " for " + sPath + " -> " + e.GetType().Name + ": " + e.Message);
			}

			/// <summary>
			/// Lists the parent folder for entries named like <paramref name="folder"/> (an explicit enumeration, unlike Directory.Exists, reports access and I/O errors).
			/// Returns null only when the parent was listed and holds no such entry; otherwise returns why absence is not established.
			/// </summary>
			private static string GetReasonFolderNotConfirmedAbsent(string folder, Func<string, string, SearchOption, IEnumerable<string>> listParent)
			{
				string parent = Path.GetDirectoryName(folder);
				try
				{
					// SecurePath is not a dependency. The only caller passes the fixed Files\SyncInfo folder under the DMA root already being read
					// (local or behind the open share); this read-only, exact-name, top-level listing treats any listing failure as not absent.
#pragma warning disable SLC_SC0001
					IEnumerable<string> entries = listParent == null
						? Directory.EnumerateFileSystemEntries(parent, Path.GetFileName(folder), SearchOption.TopDirectoryOnly)
						: listParent(parent, Path.GetFileName(folder), SearchOption.TopDirectoryOnly);
#pragma warning restore SLC_SC0001
					return entries.Any()
						? "an entry with that name exists in " + parent + " but could not be read"
						: null;
				}
				catch (Exception e) when (!AutomationControlFlow.IsControlFlow(e))
				{
					return "its parent folder " + parent + " could not be listed (" + e.GetType().Name + ")";
				}
			}

			#region Classes
			public class ServiceDetails
			{
				public int DMAID { get; set; }
				public int ID { get; set; }
				public string Name { get; set; }
				public List<PropertyDetails> Props { get; set; }

				private ServiceDetails(XDocument xDoc)
				{
					var ns = xDoc.Root.GetDefaultNamespace();

					var Service = xDoc.Element(ns + "Service");

					DMAID = Convert.ToInt32(Service.Attribute("dmaid").Value);
					ID = Convert.ToInt32(Service.Attribute("id").Value);
					Name = Service.Attribute("name").Value;
					Props = new List<PropertyDetails>();
					var properties = Service.Element(ns + "Properties");
					if (properties != null)
					{
						var props = properties.Elements(ns + "Property");
						if (props != null)
						{
							foreach (var prop in props)
							{
								if (prop.Attribute("name") != null && prop.Attribute("value") != null)
								{
									Props.Add(new PropertyDetails(prop.Attribute("name").Value, prop.Attribute("value").Value));
								}
							}
						}
					}
				}

				private ServiceDetails(Int32 iDMAID, Int32 iID, string sName, List<PropertyDetails> lProps)
				{
					DMAID = iDMAID;
					ID = iID;
					Name = sName;
					Props = lProps;
				}

				public static ServiceDetails GetServiceDetails(ScriptData scriptData, string sPath)
				{
					XDocument xDoc = LoadFolderXml(scriptData, "ServiceDetails", sPath);
					if (xDoc == null)
					{
						return null;
					}

					try
					{
						return new ServiceDetails(xDoc);
					}
					catch (Exception e) when (!AutomationControlFlow.IsControlFlow(e))
					{
						scriptData.AddError("Failed to parse ServiceDetails for " + sPath + " -> " + e.GetType().Name + ": " + e.Message);
						return null;
					}
				}
				public static ServiceDetails GetServiceDetails2(ScriptData scriptData, string sPath)
				{
					try
					{
						int iDMAID = 0;
						int iID = 0;
						string sName = null;
						List<PropertyDetails> lProps = new List<PropertyDetails>();

						using (XmlReader reader = XmlReader.Create(sPath))
						{
							if (!reader.IsStartElement("Service"))
							{
								scriptData.AddError("Failed to start reading service: " + sPath);
							}

							iDMAID = Convert.ToInt32(reader.GetAttribute("dmaid"));
							iID = Convert.ToInt32(reader.GetAttribute("id"));
							sName = reader.GetAttribute("name");
							if (reader.ReadToDescendant("Properties"))
							{
								using (var subtree = reader.ReadSubtree())
								{
									while (subtree.Read())
									{
										if (subtree.NodeType == XmlNodeType.Element && subtree.Name == "Property")
										{
											lProps.Add(new PropertyDetails(subtree.GetAttribute("name"), subtree.GetAttribute("value")));
										}
									}
								}
							}
						}

						return new ServiceDetails(iDMAID, iID, sName, lProps);
					}
					catch (Exception e)
					{
						scriptData.AddError("Failed to parse ServiceDetails for " + sPath + " -> " + e.GetType().Name + ": " + e.Message);
						return null;
					}
				}
				public bool Equals(ServiceDetails compare, out string Logging)
				{
					StringBuilder sb = new StringBuilder();
					bool equal = true;

					if (DMAID != compare.DMAID || ID != compare.ID)
					{
						sb.Append("DMA/ID|");
						equal = false;
					}
					if (Name != compare.Name)
					{
						sb.Append("Name|");
						equal = false;
					}
					var comp = new MultiSetComparer<PropertyDetails>();
					if (Props.Count() != 0 || Props.Count() != 0)
					{
						if (comp.Equals(Props, compare.Props))
						{
							sb.Append("Properties");
							equal = false;
						}
					}

					Logging = sb.ToString();
					return equal;
				}
				public bool Equals(ServiceHelper.ScriptService compare, out string Logging)
				{
					StringBuilder sb = new StringBuilder();
					bool equal = true;

					if (DMAID != compare.iDataMinerID || ID != compare.iServiceID)
					{
						sb.Append("DMA/ID|");
						equal = false;
					}
					if (Name != compare.Name)
					{
						sb.Append("Name|");
						equal = false;
					}

					Logging = sb.ToString();
					return equal;
				}
			}

			public class ElementDetails
			{
				public int DMAID { get; set; }
				public int ELID { get; set; }
				public string Name { get; set; }
				public string Protocol { get; set; }
				public string Version { get; set; }
				public List<PropertyDetails> Props { get; set; }

				private ElementDetails(XDocument xDoc)
				{
					var ns = xDoc.Root.GetDefaultNamespace();

					var Element = xDoc.Element(ns + "Element");

					DMAID = Convert.ToInt32(Element.Attribute("dataMinerId").Value);
					ELID = Convert.ToInt32(Element.Attribute("id").Value);
					Name = Element.Element(ns + "Name").Value;
					Protocol = Element.Element(ns + "Protocol").Element(ns + "Name").Value;
					Version = Element.Element(ns + "Protocol").Element(ns + "Version").Value;
					Props = new List<PropertyDetails>();
					var props = Element.Element(ns + "Properties").Elements(ns + "Property");
					foreach (var prop in props)
					{
						if (prop.Attribute("name") != null && prop.Attribute("value") != null)
						{
							Props.Add(new PropertyDetails(prop.Attribute("name").Value, prop.Attribute("value").Value));
						}
					}
				}

				public static ElementDetails GetElementDetails(ScriptData scriptData, string sPath)
				{
					XDocument xDoc = LoadFolderXml(scriptData, "ElementDetails", sPath);
					if (xDoc == null)
					{
						return null;
					}

					try
					{
						return new ElementDetails(xDoc);
					}
					catch (Exception e) when (!AutomationControlFlow.IsControlFlow(e))
					{
						scriptData.AddError("Failed to parse ElementDetails for " + sPath + " -> " + e.GetType().Name + ": " + e.Message);
						return null;
					}
				}

				public bool Equals(ElementDetails compare, out string Logging)
				{
					StringBuilder sb = new StringBuilder();
					bool equal = true;

					if (DMAID != compare.DMAID || ELID != compare.ELID)
					{
						sb.Append("DMA/ELID|");
						equal = false;
					}
					if (Name != compare.Name)
					{
						sb.Append("Name|");
						equal = false;
					}
					if (Protocol != compare.Protocol || Version != compare.Version)
					{
						sb.Append("Protocol/Version|");
						equal = false;
					}
					var comp = new MultiSetComparer<PropertyDetails>();
					if (Props.Count() != 0 || Props.Count() != 0)
					{
						if (comp.Equals(Props, compare.Props))
						{
							sb.Append("Properties");
							equal = false;
						}
					}
					Logging = sb.ToString();
					return equal;
				}
				public bool Equals(ElementHelper.ScriptElement compare, out string Logging)
				{
					//TODO INCLUDE PROPERTIES
					StringBuilder sb = new StringBuilder();
					bool equal = true;

					if (DMAID != compare.iDataMinerID || ELID != compare.iElementID)
					{
						sb.Append("DMA/ELID|");
						equal = false;
					}
					if (Name != compare.Name)
					{
						sb.Append("Name|");
						equal = false;
					}
					if (Protocol != compare.ProtocolName || Version != compare.Version)
					{
						sb.Append("Protocol/Version");
						equal = false;
					}
					Logging = sb.ToString();
					return equal;
				}
			}

			public class PropertyDetails : IEquatable<PropertyDetails>
			{
				public String Name { get; set; }
				public String Value { get; set; }
				public PropertyDetails(string sName, string sValue)
				{
					Name = sName;
					Value = sValue;
				}

				public bool Equals(PropertyDetails compare)
				{
					if (Name == compare.Name && Value == compare.Value)
					{
						return true;
					}
					return false;
				}
			}

			public class SyncInfoDetails
			{
				public string Type { get; set; }
				public DateTime Time { get; set; }
				public string file { get; set; }

				private SyncInfoDetails(string sType, string sTime, string sFile)
				{
					Type = sType;
					file = sFile;
					DateTime dtTime;
					if (DateTime.TryParseExact(sTime, "yyyy-MM-dd HH:mm:ss#fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out dtTime))
					{
						Time = dtTime;
					}
				}

				private static Dictionary<string, SyncInfoDetails> GetDetailsFromFile(XDocument xDoc)
				{
					Dictionary<string, SyncInfoDetails> dictDetails = new Dictionary<string, SyncInfoDetails>();
					var ns = xDoc.Root.GetDefaultNamespace();

					var Root = xDoc.Element(ns + "Changes");
					var Changes = Root.Elements(ns + "Change");

					foreach (var change in Changes)
					{
						if (change.Attribute("type") != null && change.Attribute("time") != null && change.Attribute("file") != null)
						{
							string sFile = change.Attribute("file").Value;
							dictDetails[sFile] = new SyncInfoDetails(change.Attribute("type").Value, change.Attribute("time").Value, sFile);
						}
					}

					return dictDetails;
				}

				public static Dictionary<string, SyncInfoDetails> GetSyncDetails(ScriptData scriptdata, string sPath, Func<string, string, SearchOption, IEnumerable<string>> listSyncInfoParent = null)
				{
					// SyncInfo is an optional comparison: a confirmed-absent Files\SyncInfo folder only skips it, like a missing sync file.
					XDocument xDoc = LoadFolderXml(scriptdata, "SyncInfo", sPath, Path.GetDirectoryName(sPath), listSyncInfoParent);
					if (xDoc == null)
					{
						return null;
					}

					try
					{
						return GetDetailsFromFile(xDoc);
					}
					catch (Exception e) when (!AutomationControlFlow.IsControlFlow(e))
					{
						scriptdata.AddError("Failed to parse SyncInfo for " + sPath + " -> " + e.GetType().Name + ": " + e.Message);
						return null;
					}
				}
			}
			#endregion
		}
	}

	internal class MultiSetComparer<T> : IEqualityComparer<IEnumerable<T>>
	{
		private readonly IEqualityComparer<T> m_comparer;
		public MultiSetComparer(IEqualityComparer<T> comparer = null)
		{
			m_comparer = comparer ?? EqualityComparer<T>.Default;
		}

		public bool Equals(IEnumerable<T> first, IEnumerable<T> second)
		{
			if (first == null)
				return second == null;

			if (second == null)
				return false;

			if (ReferenceEquals(first, second))
				return true;

			if (first is ICollection<T> && second is ICollection<T>)
			{
				ICollection<T> firstCollection = first as ICollection<T>;
				ICollection<T> secondCollection = second as ICollection<T>;
				if (firstCollection.Count != secondCollection.Count)
					return false;

				if (firstCollection.Count == 0)
					return true;
			}

			return !HaveMismatchedElement(first, second);
		}

		private bool HaveMismatchedElement(IEnumerable<T> first, IEnumerable<T> second)
		{
			int firstNullCount;
			int secondNullCount;

			var firstElementCounts = GetElementCounts(first, out firstNullCount);
			var secondElementCounts = GetElementCounts(second, out secondNullCount);

			if (firstNullCount != secondNullCount || firstElementCounts.Count != secondElementCounts.Count)
				return true;

			foreach (var kvp in firstElementCounts)
			{
				var firstElementCount = kvp.Value;
				int secondElementCount;
				secondElementCounts.TryGetValue(kvp.Key, out secondElementCount);

				if (firstElementCount != secondElementCount)
					return true;
			}

			return false;
		}

		private Dictionary<T, int> GetElementCounts(IEnumerable<T> enumerable, out int nullCount)
		{
			var dictionary = new Dictionary<T, int>(m_comparer);
			nullCount = 0;

			foreach (T element in enumerable)
			{
				if (element == null)
				{
					nullCount++;
				}
				else
				{
					int num;
					dictionary.TryGetValue(element, out num);
					num++;
					dictionary[element] = num;
				}
			}

			return dictionary;
		}

		public int GetHashCode(IEnumerable<T> enumerable)
		{
			if (enumerable == null) throw new ArgumentNullException("enumerable");

			int hash = 17;

			foreach (T val in enumerable.OrderBy(x => x))
				hash = hash * 23 + ((val == null) ? 42 : GetHashCode());

			return hash;
		}
	}

	/// <summary>
	/// Provides access to a network share.
	/// </summary>
	internal class NetworkShareAccesser : IDisposable
	{
		private string _remoteUncName;
		private string _remoteComputerName;

		public string RemoteComputerName
		{
			get
			{
				return this._remoteComputerName;
			}
			set
			{
				this._remoteComputerName = value;
				this._remoteUncName = @"\\" + this._remoteComputerName;
			}
		}

		public string UserName
		{
			get;
			set;
		}
		public string Password
		{
			get;
			set;
		}

		#region Consts

		private const int RESOURCE_CONNECTED = 0x00000001;
		private const int RESOURCE_GLOBALNET = 0x00000002;
		private const int RESOURCE_REMEMBERED = 0x00000003;

		private const int RESOURCETYPE_ANY = 0x00000000;
		private const int RESOURCETYPE_DISK = 0x00000001;
		private const int RESOURCETYPE_PRINT = 0x00000002;

		private const int RESOURCEDISPLAYTYPE_GENERIC = 0x00000000;
		private const int RESOURCEDISPLAYTYPE_DOMAIN = 0x00000001;
		private const int RESOURCEDISPLAYTYPE_SERVER = 0x00000002;
		private const int RESOURCEDISPLAYTYPE_SHARE = 0x00000003;
		private const int RESOURCEDISPLAYTYPE_FILE = 0x00000004;
		private const int RESOURCEDISPLAYTYPE_GROUP = 0x00000005;

		private const int RESOURCEUSAGE_CONNECTABLE = 0x00000001;
		private const int RESOURCEUSAGE_CONTAINER = 0x00000002;


		private const int CONNECT_INTERACTIVE = 0x00000008;
		private const int CONNECT_PROMPT = 0x00000010;
		private const int CONNECT_REDIRECT = 0x00000080;
		private const int CONNECT_UPDATE_PROFILE = 0x00000001;
		private const int CONNECT_COMMANDLINE = 0x00000800;
		private const int CONNECT_CMD_SAVECRED = 0x00001000;

		private const int CONNECT_LOCALDRIVE = 0x00000100;

		#endregion

		#region Errors

		private const int NO_ERROR = 0;

		private const int ERROR_ACCESS_DENIED = 5;
		private const int ERROR_ALREADY_ASSIGNED = 85;
		private const int ERROR_BAD_DEVICE = 1200;
		private const int ERROR_BAD_NET_NAME = 67;
		private const int ERROR_BAD_PROVIDER = 1204;
		private const int ERROR_CANCELLED = 1223;
		private const int ERROR_EXTENDED_ERROR = 1208;
		private const int ERROR_INVALID_ADDRESS = 487;
		private const int ERROR_INVALID_PARAMETER = 87;
		private const int ERROR_INVALID_PASSWORD = 1216;
		private const int ERROR_MORE_DATA = 234;
		private const int ERROR_NO_MORE_ITEMS = 259;
		private const int ERROR_NO_NET_OR_BAD_PATH = 1203;
		private const int ERROR_NO_NETWORK = 1222;

		private const int ERROR_BAD_PROFILE = 1206;
		private const int ERROR_CANNOT_OPEN_PROFILE = 1205;
		private const int ERROR_DEVICE_IN_USE = 2404;
		private const int ERROR_NOT_CONNECTED = 2250;
		private const int ERROR_OPEN_FILES = 2401;

		#endregion

		#region PInvoke Signatures

		[DllImport("Mpr.dll")]
		private static extern int WNetUseConnection(
			IntPtr hwndOwner,
			NETRESOURCE lpNetResource,
			string lpPassword,
			string lpUserID,
			int dwFlags,
			string lpAccessName,
			string lpBufferSize,
			string lpResult
			);

		[DllImport("Mpr.dll")]
		private static extern int WNetCancelConnection2(
			string lpName,
			int dwFlags,
			bool fForce
			);

		[StructLayout(LayoutKind.Sequential)]
		private class NETRESOURCE
		{
			public int dwScope = 0;
			public int dwType = 0;
			public int dwDisplayType = 0;
			public int dwUsage = 0;
			public string lpLocalName = "";
			public string lpRemoteName = "";
			public string lpComment = "";
			public string lpProvider = "";
		}

		#endregion

		/// <summary>
		/// Creates a NetworkShareAccesser for the given computer name. The user will be promted to enter credentials
		/// </summary>
		/// <param name="remoteComputerName"></param>
		/// <returns></returns>
		public static NetworkShareAccesser Access(string remoteComputerName)
		{
			return new NetworkShareAccesser(remoteComputerName);
		}

		/// <summary>
		/// Creates a NetworkShareAccesser for the given computer name using the given domain/computer name, username and password.
		/// </summary>
		/// <param name="remoteComputerName"></param>
		/// <param name="domainOrComuterName"></param>
		/// <param name="userName"></param>
		/// <param name="password"></param>
		public static NetworkShareAccesser Access(string remoteComputerName, string domainOrComuterName, string userName, string password)
		{
			return new NetworkShareAccesser(remoteComputerName,
											domainOrComuterName + @"\" + userName,
											password);
		}

		/// <summary>
		/// Creates a NetworkShareAccesser for the given computer name using the given username (format: domainOrComputername\Username) and password
		/// </summary>
		/// <param name="remoteComputerName"></param>
		/// <param name="userName"></param>
		/// <param name="password"></param>
		public static NetworkShareAccesser Access(string remoteComputerName, string userName, string password)
		{
			return new NetworkShareAccesser(remoteComputerName,
											userName,
											password);
		}

		private NetworkShareAccesser(string remoteComputerName)
		{
			RemoteComputerName = remoteComputerName;

			this.ConnectToShare(this._remoteUncName, null, null, true);
		}

		private NetworkShareAccesser(string remoteComputerName, string userName, string password)
		{
			RemoteComputerName = remoteComputerName;
			UserName = userName;
			Password = password;

			this.ConnectToShare(this._remoteUncName, this.UserName, this.Password, false);
		}

		private void ConnectToShare(string remoteUnc, string username, string password, bool promptUser)
		{
			NETRESOURCE nr = new NETRESOURCE
			{
				dwType = RESOURCETYPE_DISK,
				lpRemoteName = remoteUnc
			};

			int result;
			if (promptUser)
			{
				result = WNetUseConnection(IntPtr.Zero, nr, "", "", CONNECT_INTERACTIVE | CONNECT_PROMPT, null, null, null);
			}
			else
			{
				result = WNetUseConnection(IntPtr.Zero, nr, password, username, 0, null, null, null);
			}

			if (result != NO_ERROR)
			{
				throw new Win32Exception(result);
			}
		}

		private void DisconnectFromShare(string remoteUnc)
		{
			int result = WNetCancelConnection2(remoteUnc, CONNECT_UPDATE_PROFILE, false);
			if (result != NO_ERROR)
			{
				throw new Win32Exception(result);
			}
		}

		/// <summary>
		/// Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
		/// </summary>
		/// <filterpriority>2</filterpriority>
		public void Dispose()
		{
			this.DisconnectFromShare(this._remoteUncName);
		}
	}
}

namespace Skyline.Automation.Testing
{
	using System;
	using System.Collections.Generic;
	using System.ComponentModel;
	using System.Diagnostics;
	using System.Globalization;
	using System.IO;
	using System.Linq;
	using System.Net;
	using System.Net.NetworkInformation;
	using System.Text;
	using System.Threading.Tasks;
	using Microsoft.Win32;
	using Skyline.DataMiner.Automation;
	using Skyline.DataMiner.Net.Messages;

	public static class AutomationControlFlow
	{
		public static bool IsControlFlow(Exception ex)
		{
			return ex is ScriptAbortException || ex is ScriptForceAbortException || ex is ScriptTimeoutException;
		}
	}

	/// <summary>
	/// The folders of a DMA (share connection or enumeration) could not be retrieved, so the sync check cannot complete.
	/// The message is stable and non-secret; the original failure is kept as the inner exception.
	/// </summary>
	public sealed class FolderRetrievalException : Exception
	{
		private FolderRetrievalException(string message, Exception innerException) : base(message, innerException)
		{
		}

		/// <summary>Records the failure in the report errors (as before) and returns the exception that ends the sync check as interrupted.</summary>
		public static FolderRetrievalException FromFailure(ScriptData scriptdata, int dmaId, Exception failure)
		{
			scriptdata.AddError("RetrieveInfoFromFolders Exception -> " + failure.GetType().Name + ": " + failure.Message);
			return new FolderRetrievalException("The folder information of DMA " + dmaId.ToString(CultureInfo.InvariantCulture) + " could not be retrieved or compared (" + failure.GetType().Name + ").", failure);
		}
	}

	public enum FailoverRole
	{
		Standalone,
		Main,
		Backup,
	}

	/// <summary>
	/// Plain snapshot of one GetDataMinerInfoResponseMessage row, so the preflight decisions do not depend on SLNet types.
	/// </summary>
	public sealed class AgentInfo
	{
		public bool IsTyped { get; set; }

		public string RowTypeName { get; set; }

		public int Id { get; set; }

		public string ComputerName { get; set; }

		public string PrimaryIP { get; set; }

		public Guid DataMinerGuid { get; set; }

		public bool IsFailover { get; set; }

		public string[] FailoverRawIPs { get; set; }

		public bool FailoverIsBackup { get; set; }

		public string FailoverPartnerName { get; set; }

		public bool IsSwarmingEnabled { get; set; }

		public bool IsConnectionNormal { get; set; }

		public string ConnectionState { get; set; }

		public string Label
		{
			get { return "DMA " + Id.ToString(CultureInfo.InvariantCulture) + " '" + (String.IsNullOrEmpty(ComputerName) ? "?" : ComputerName) + "'"; }
		}

		public static AgentInfo FromMessage(DMSMessage message)
		{
			GetDataMinerInfoResponseMessage info = message as GetDataMinerInfoResponseMessage;
			if (info == null)
			{
				return new AgentInfo { IsTyped = false, RowTypeName = message == null ? "null" : message.GetType().FullName };
			}

			return new AgentInfo
			{
				IsTyped = true,
				RowTypeName = info.GetType().FullName,
				Id = info.ID,
				ComputerName = info.ComputerName,
				PrimaryIP = info.PrimaryIP,
				DataMinerGuid = info.DataMinerGuid,
				IsFailover = info.IsFailover,
				FailoverRawIPs = info.FailoverRawIPs,
				FailoverIsBackup = info.FailoverIsBackup,
				FailoverPartnerName = info.FailoverPartnerName,
				IsSwarmingEnabled = info.IsSwarmingEnabled,
				IsConnectionNormal = info.ConnectionState == DataMinerAgentConnectionState.Normal,
				ConnectionState = info.ConnectionState.ToString(),
			};
		}
	}

	public sealed class InfoQueryResult
	{
		public List<AgentInfo> Rows { get; set; }

		public string Error { get; set; }

		public static InfoQueryResult Query(Func<DMSMessage[]> send, out DMSMessage[] rawRows)
		{
			rawRows = null;
			try
			{
				rawRows = send();
				return new InfoQueryResult { Rows = rawRows == null ? null : rawRows.Select(AgentInfo.FromMessage).ToList() };
			}
			catch (Exception ex) when (!AutomationControlFlow.IsControlFlow(ex))
			{
				return new InfoQueryResult { Error = ex.GetType().Name + ": " + ex.Message };
			}
		}
	}

	public enum SwarmingStatus
	{
		Unknown,
		Disabled,
		Enabled,
	}

	public sealed class SwarmingGateResult
	{
		public SwarmingGateResult()
		{
			Notes = new List<string>();
			Source = "not determined";
		}

		public SwarmingStatus Status { get; set; }

		public string Source { get; set; }

		public string Reason { get; set; }

		public List<string> Notes { get; private set; }

		public AgentInfo LocalAgent { get; set; }

		public bool AllowsSyncCheck
		{
			get { return Status == SwarmingStatus.Disabled; }
		}

		public string OperatorMessage
		{
			get
			{
				switch (Status)
				{
					case SwarmingStatus.Disabled:
						return null;
					case SwarmingStatus.Enabled:
						return SwarmingGate.EnabledMessage;
					default:
						return SwarmingGate.UnknownMessage;
				}
			}
		}
	}

	/// <summary>
	/// Identity checks on DataMinerInfo rows. SLNet fills placeholder rows (default message, OtherCluster/Invalid/Unknown dummies)
	/// with ID 0 or with the host string as name and address, so a row only counts when its identity is positively meaningful.
	/// </summary>
	public static class AgentIdentity
	{
		/// <summary>Returns null when the row positively identifies one connected DataMiner Agent and its physical host(s), otherwise the reason it does not.</summary>
		public static string GetIdentityProblem(AgentInfo row)
		{
			return GetAgentProblem(row) ?? GetFailoverProblem(row);
		}

		/// <summary>Returns null when the row positively identifies one connected DataMiner Agent (Failover host details are not checked).</summary>
		public static string GetAgentProblem(AgentInfo row)
		{
			if (row == null || !row.IsTyped)
			{
				return "the row is not DataMiner Agent info (" + (row == null ? "null" : row.RowTypeName) + ")";
			}

			if (!row.IsConnectionNormal)
			{
				return "ConnectionState is " + row.ConnectionState + " (Normal is required)";
			}

			if (row.Id <= 0)
			{
				return "DMA ID " + row.Id.ToString(CultureInfo.InvariantCulture) + " is not a valid DataMiner ID";
			}

			if (String.IsNullOrWhiteSpace(row.ComputerName))
			{
				return "the computer name is empty";
			}

			if (!IsValidHostAddress(row.PrimaryIP))
			{
				return "the primary address '" + row.PrimaryIP + "' is not a valid host address";
			}

			return null;
		}

		/// <summary>SLNet fills FailoverRawIPs (Main, Backup) only when IsFailover is true; anything else leaves the physical hosts unresolved.</summary>
		public static string GetFailoverProblem(AgentInfo row)
		{
			string[] raw = row.FailoverRawIPs ?? new string[0];
			if (!row.IsFailover)
			{
				return raw.Length == 0 ? null : "IsFailover is false but " + raw.Length.ToString(CultureInfo.InvariantCulture) + " Failover address(es) are reported";
			}

			if (raw.Length != 2)
			{
				return "IsFailover is true but " + raw.Length.ToString(CultureInfo.InvariantCulture) + " physical Failover address(es) are reported (2 expected)";
			}

			if (!IsValidHostAddress(raw[0]) || !IsValidHostAddress(raw[1]))
			{
				return "the physical Failover addresses ('" + raw[0] + "', '" + raw[1] + "') are not both valid host addresses";
			}

			if (String.Equals(raw[0].Trim(), raw[1].Trim(), StringComparison.OrdinalIgnoreCase))
			{
				return "Main and Backup report the same physical address '" + raw[0].Trim() + "'";
			}

			return null;
		}

		public static bool IsValidHostAddress(string address)
		{
			if (String.IsNullOrWhiteSpace(address))
			{
				return false;
			}

			UriHostNameType type = Uri.CheckHostName(address.Trim());
			return type == UriHostNameType.Dns || type == UriHostNameType.IPv4 || type == UriHostNameType.IPv6;
		}

		/// <summary>True when both rows describe the same agent on the same physical host(s) in the same Failover role.</summary>
		public static bool IsSameIdentity(AgentInfo a, AgentInfo b)
		{
			if (a.Id != b.Id || a.DataMinerGuid != b.DataMinerGuid || a.IsFailover != b.IsFailover)
			{
				return false;
			}

			if (!String.Equals((a.ComputerName ?? String.Empty).Trim(), (b.ComputerName ?? String.Empty).Trim(), StringComparison.OrdinalIgnoreCase)
				|| !String.Equals((a.PrimaryIP ?? String.Empty).Trim(), (b.PrimaryIP ?? String.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}

			if (!a.IsFailover)
			{
				return true;
			}

			string[] ra = a.FailoverRawIPs ?? new string[0];
			string[] rb = b.FailoverRawIPs ?? new string[0];
			return a.FailoverIsBackup == b.FailoverIsBackup
				&& ra.Length == rb.Length
				&& ra.Select(s => (s ?? String.Empty).Trim()).SequenceEqual(rb.Select(s => (s ?? String.Empty).Trim()), StringComparer.OrdinalIgnoreCase);
		}
	}

	/// <summary>
	/// Decides whether the sync check may run. The local agent's own LocalDataMinerInfo is authoritative, but only when it
	/// positively identifies the agent. "Disabled" additionally requires a connected (ConnectionState Normal) DataMinerInfo row with
	/// the same identity that agrees. Missing, placeholder or contradicting data is Unknown, never Disabled.
	/// </summary>
	public static class SwarmingGate
	{
		public const string EnabledMessage = "Sync Check is not intended for use on DataMiner Systems with Swarming enabled.";
		public const string UnknownMessage = "Sync Check was not started because the Swarming status of the DataMiner System could not be confirmed.";

		public static SwarmingGateResult Evaluate(InfoQueryResult local, InfoQueryResult cluster)
		{
			SwarmingGateResult result = new SwarmingGateResult();

			if (local == null || local.Error != null)
			{
				return Unknown(result, "LocalDataMinerInfo request failed: " + (local == null ? "no result" : local.Error));
			}

			if (local.Rows == null || local.Rows.Count == 0)
			{
				return Unknown(result, "LocalDataMinerInfo returned no rows.");
			}

			if (local.Rows.Count != 1)
			{
				return Unknown(result, "LocalDataMinerInfo returned " + local.Rows.Count.ToString(CultureInfo.InvariantCulture) + " rows; exactly 1 was expected.");
			}

			AgentInfo agent = local.Rows[0];
			if (agent == null || !agent.IsTyped)
			{
				return Unknown(result, "LocalDataMinerInfo did not return local agent info (" + (agent == null ? "null" : agent.RowTypeName) + ").");
			}

			result.LocalAgent = agent;
			result.Source = "LocalDataMinerInfo of local " + agent.Label + " (IsSwarmingEnabled=" + agent.IsSwarmingEnabled + ")";

			string localProblem = AgentIdentity.GetAgentProblem(agent);
			if (localProblem != null)
			{
				return Unknown(result, "LocalDataMinerInfo does not positively identify the local agent: " + localProblem + "; its Swarming flag (" + agent.IsSwarmingEnabled + ") was not used.");
			}

			if (agent.IsSwarmingEnabled)
			{
				result.Status = SwarmingStatus.Enabled;
				result.Reason = "The local DataMiner Agent reports Swarming enabled.";
				return result;
			}

			if (cluster == null || cluster.Error != null)
			{
				return Unknown(result, "DataMinerInfo request failed (" + (cluster == null ? "no result" : cluster.Error) + "); the cluster could not be cross-checked.");
			}

			if (cluster.Rows == null || cluster.Rows.Count == 0)
			{
				return Unknown(result, "DataMinerInfo returned no rows; the cluster could not be cross-checked.");
			}

			int corroborating = 0;
			foreach (AgentInfo row in cluster.Rows)
			{
				if (row == null || !row.IsTyped)
				{
					return Unknown(result, "DataMinerInfo contains a row that is not DataMiner Agent info (" + (row == null ? "null" : row.RowTypeName) + "); the Swarming status of that agent is unknown.");
				}

				if (!row.IsConnectionNormal)
				{
					result.Notes.Add(row.Label + " has ConnectionState " + row.ConnectionState + "; its cached Swarming flag (" + row.IsSwarmingEnabled + ") was not used.");
					continue;
				}

				string rowProblem = AgentIdentity.GetAgentProblem(row);
				if (rowProblem != null)
				{
					return Unknown(result, "DataMinerInfo contains a row with ConnectionState Normal that does not identify a DataMiner Agent (" + rowProblem + "); the Swarming status of that agent cannot be verified.");
				}

				if (row.IsSwarmingEnabled)
				{
					return Unknown(result, "Connected " + row.Label + " reports Swarming enabled while the local agent reports it disabled.");
				}

				if (row.Id == agent.Id)
				{
					if (!AgentIdentity.IsSameIdentity(agent, row))
					{
						return Unknown(result, "Connected " + row.Label + " has the local DMA ID but a different identity (computer name, address, DataMiner GUID or Failover role) than LocalDataMinerInfo.");
					}

					corroborating++;
				}
			}

			if (corroborating == 0)
			{
				return Unknown(result, "The local " + agent.Label + " is not listed as a connected agent with the same identity in DataMinerInfo.");
			}

			result.Status = SwarmingStatus.Disabled;
			result.Reason = "All connected DataMiner Agents report that Swarming is disabled.";
			return result;
		}

		private static SwarmingGateResult Unknown(SwarmingGateResult result, string reason)
		{
			result.Status = SwarmingStatus.Unknown;
			result.Reason = reason;
			return result;
		}
	}

	public sealed class RegionalTarget
	{
		public RegionalTarget()
		{
			AlsoReportedAs = new List<string>();
		}

		public string Address { get; set; }

		public FailoverRole Role { get; set; }

		public int DmaId { get; set; }

		public string ComputerName { get; set; }

		/// <summary>
		/// True only when ComputerName is the Windows computer name the host reported about itself (GetDataMinerInfoResponseMessage.ComputerName).
		/// The partner of a Failover pair is named through FailoverPartnerName, which is a logical DataMiner name, not a verified Windows name.
		/// </summary>
		public bool ComputerNameVerified { get; set; }

		public List<string> AlsoReportedAs { get; private set; }

		/// <summary>True when the address is reported for more than one distinct host, so a read value could not be attributed to one of them.</summary>
		public bool AddressAmbiguous { get; set; }

		public string Label
		{
			get
			{
				return Role.ToString().ToUpperInvariant() + " DMA " + DmaId.ToString(CultureInfo.InvariantCulture) + " '" + (String.IsNullOrEmpty(ComputerName) ? "?" : ComputerName) + "' => " + Address;
			}
		}
	}

	public sealed class RegionalTopology
	{
		public RegionalTopology()
		{
			Targets = new List<RegionalTarget>();
			Issues = new List<string>();
			Notes = new List<string>();
			UncoveredHosts = new List<string>();
		}

		public List<RegionalTarget> Targets { get; private set; }

		public List<string> Issues { get; private set; }

		public List<string> Notes { get; private set; }

		/// <summary>Expected physical hosts that are not in Targets, so they are never read or compared.</summary>
		public List<string> UncoveredHosts { get; private set; }
	}

	/// <summary>
	/// Derives the physical hosts from connected DataMinerInfo rows: PrimaryIP for a standalone agent, FailoverRawIPs[0]/[1]
	/// for Failover Main/Backup (never the virtual IP), with names normalized using FailoverIsBackup. Rows that are not connected
	/// or do not positively identify their host(s) are never probed; their expected hosts are reported as not covered.
	/// Every address that any typed row claims (including unverified rows and Failover virtual addresses) is collected first: a host is
	/// only read when all claims on its address corroborate the same agent, role and physical pair, with at most one independently verified
	/// name, and when the address can name one physical remote host. Names and addresses are not resolved,
	/// so different names or addresses for one host are not detected.
	/// </summary>
	public static class RegionalTopologyBuilder
	{
		public static RegionalTopology Build(IList<AgentInfo> rows)
		{
			RegionalTopology topology = new RegionalTopology();
			if (rows == null || rows.Count == 0)
			{
				topology.Issues.Add("No DataMiner Agents were returned by DataMinerInfo; no host was checked.");
				topology.UncoveredHosts.Add("all DataMiner Agents");
				return topology;
			}

			List<AddressClaim> claims = new List<AddressClaim>();
			for (int i = 0; i < rows.Count; i++)
			{
				AgentInfo row = rows[i];
				if (row == null || !row.IsTyped)
				{
					topology.Issues.Add("DataMinerInfo row " + i.ToString(CultureInfo.InvariantCulture) + " is not DataMiner Agent info (" + (row == null ? "null" : row.RowTypeName) + "); its host(s) are not covered.");
					topology.UncoveredHosts.Add("host(s) of DataMinerInfo row " + i.ToString(CultureInfo.InvariantCulture));
					continue;
				}

				string problem = AgentIdentity.GetIdentityProblem(row);
				if (problem != null)
				{
					string hosts = row.IsFailover ? "MAIN and BACKUP hosts" : "host(s)";
					topology.Issues.Add(row.Label + ": " + problem + "; its " + hosts + " were not read (no connection or credentials are sent to unverified addresses, and the Failover virtual IP is never used).");
					if (row.IsFailover)
					{
						topology.UncoveredHosts.Add("MAIN host of " + row.Label);
						topology.UncoveredHosts.Add("BACKUP host of " + row.Label);
					}
					else
					{
						topology.UncoveredHosts.Add("host(s) of " + row.Label);
					}

					foreach (string address in new[] { row.PrimaryIP }.Concat(row.FailoverRawIPs ?? new string[0]).Where(AgentIdentity.IsValidHostAddress))
					{
						claims.Add(AddressClaim.Create(address, row, FailoverRole.Standalone, null, false, false, "the unverified DataMinerInfo row of " + row.Label));
					}

					continue;
				}

				if (!row.IsFailover)
				{
					claims.Add(AddressClaim.Create(row.PrimaryIP, row, FailoverRole.Standalone, row.ComputerName, true, true, null));
					continue;
				}

				string mainName = row.FailoverIsBackup ? row.FailoverPartnerName : row.ComputerName;
				string backupName = row.FailoverIsBackup ? row.ComputerName : row.FailoverPartnerName;
				AddressClaim main = AddressClaim.Create(row.FailoverRawIPs[0], row, FailoverRole.Main, mainName, !row.FailoverIsBackup, true, null);
				AddressClaim backup = AddressClaim.Create(row.FailoverRawIPs[1], row, FailoverRole.Backup, backupName, row.FailoverIsBackup, true, null);
				claims.Add(main);
				claims.Add(backup);

				// The PrimaryIP of a Failover row is the address of the group. It only names a physical host when it is one of the pair's own addresses,
				// which requires an exact canonical match: an overlap of collision keys (for example "192.168.010.5", which can read as 192.168.10.5 or
				// 192.168.8.5) is ambiguous, so such a group address is kept as a claim and collides with every host it could name.
				AddressClaim group = AddressClaim.Create(row.PrimaryIP, row, FailoverRole.Standalone, null, false, false, "the Failover group address of " + row.Label);
				if (group.Canonical == null || (group.Canonical != main.Canonical && group.Canonical != backup.Canonical))
				{
					claims.Add(group);
				}
			}

			HashSet<AddressClaim> handled = new HashSet<AddressClaim>();
			foreach (AddressClaim claim in claims.Where(c => c.Physical))
			{
				if (!handled.Add(claim))
				{
					continue;
				}

				RegionalTarget target = claim.ToTarget();
				if (claim.Canonical == null)
				{
					topology.Issues.Add(target.Label + ": the address is not in a standard form (for example an IPv4 address with leading zeros or fewer than four parts), so the host it names is uncertain and it is not read.");
					topology.UncoveredHosts.Add(target.Label);
					continue;
				}

				List<AddressClaim> group = claims.Where(c => c != claim && c.Keys.Overlaps(claim.Keys)).ToList();

				// Decided for the whole group at once, so the outcome does not depend on row order and no unverified claim can bridge
				// two different independently verified names.
				List<AddressClaim> all = new List<AddressClaim>(group) { claim };
				int verifiedNames = all.Where(c => c.NameVerified).Select(c => (c.Name ?? String.Empty).Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count();
				bool consistent = verifiedNames <= 1 && group.All(c => c.Physical && c.Canonical == claim.Canonical && claim.SameIdentity(c));

				List<AddressClaim> reported = new List<AddressClaim>();
				foreach (AddressClaim other in group)
				{
					if (consistent || claim.IsStrictDuplicate(other))
					{
						if (handled.Add(other))
						{
							if (consistent && other.NameVerified && !target.ComputerNameVerified)
							{
								target.ComputerName = other.Name;
								target.ComputerNameVerified = true;
							}

							topology.Notes.Add("Duplicate row for " + target.Label + " ignored.");
						}

						continue;
					}

					string otherLabel = other.Label ?? other.ToTarget().Label;

					// An exact repeat of a conflicting host already reported here is counted once, whichever row came first.
					if (other.Physical && other.Canonical != null && reported.Any(r => r.Physical && r.IsStrictDuplicate(other)))
					{
						if (handled.Add(other))
						{
							topology.Notes.Add("Duplicate row for " + otherLabel + " ignored.");
						}

						continue;
					}

					reported.Add(other);
					if (other.Physical && other.Canonical != null && handled.Add(other))
					{
						topology.UncoveredHosts.Add(otherLabel);
					}

					target.AlsoReportedAs.Add(otherLabel);
					target.AddressAmbiguous = true;
					topology.Issues.Add("Address " + target.Address + " is reported for both " + target.Label + " and " + otherLabel + "; its attribution is ambiguous, so it is not read (no values or credentials are attributed to either host).");
				}

				// Checked after the claims are matched, so collisions on such an address are still reported.
				string endpointProblem = GetEndpointProblem(target.Address);
				if (endpointProblem != null)
				{
					topology.Issues.Add(target.Label + ": " + endpointProblem + ", so it is not read (no connection or credentials are sent to it).");
					topology.UncoveredHosts.Add(target.Label);
					continue;
				}

				topology.Targets.Add(target);
			}

			return topology;
		}

		/// <summary>
		/// Returns null when the address can name one physical remote host, otherwise the reason it cannot: an address that is not in a standard form,
		/// the IPv4 "this network" range 0.0.0.0/8, loopback (127.0.0.0/8, ::1), the IPv6 unspecified address (::), multicast (224.0.0.0/4, ff00::/8),
		/// the IPv4 limited broadcast address, and the local DNS names localhost and *.localhost. IPv4-mapped IPv6 addresses are checked as IPv4.
		/// Directed broadcast addresses depend on the prefix length and names are not resolved, so neither is detected.
		/// </summary>
		public static string GetEndpointProblem(string rawAddress)
		{
			string canonical = CanonicalAddress(rawAddress);
			if (canonical == null)
			{
				return "the address is not in a standard form";
			}

			if (canonical == "localhost" || canonical.EndsWith(".localhost", StringComparison.Ordinal))
			{
				return "the address is a local name, not a physical host address";
			}

			IPAddress ip;
			if (!IPAddress.TryParse(canonical, out ip))
			{
				return null;
			}

			if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
			{
				byte[] bytes = ip.GetAddressBytes();
				if (bytes[0] == 0 || bytes[0] == 127 || (bytes[0] >= 224 && bytes[0] <= 239) || bytes.All(b => b == 255))
				{
					return "the address is an unspecified, loopback, multicast or broadcast address, not a physical host address";
				}

				return null;
			}

			// Compared on the address bytes: IPAddress.Equals also compares the scope ID, so "::1%3" or "::%3" would otherwise pass.
			byte[] v6 = ip.GetAddressBytes();
			bool unspecifiedOrLoopback = v6.Take(15).All(b => b == 0) && v6[15] <= 1;
			if (unspecifiedOrLoopback || ip.IsIPv6Multicast)
			{
				return "the address is an unspecified, loopback or multicast address, not a physical host address";
			}

			return null;
		}

		/// <summary>
		/// Returns the canonical form of a host address, or null when its form is ambiguous. Host names are lower-cased without a terminal dot,
		/// IPv6 is written in its canonical form (IPv4-mapped IPv6 as IPv4), and IPv4 is only accepted as four decimal parts without leading zeros:
		/// other numeric forms (octal, hexadecimal, shortened) can name a different host than they appear to.
		/// </summary>
		public static string CanonicalAddress(string rawAddress)
		{
			string ignored;
			return CanonicalAddress(rawAddress, out ignored);
		}

		private static string CanonicalAddress(string rawAddress, out string numericValue)
		{
			numericValue = null;
			string address = (rawAddress ?? String.Empty).Trim();
			IPAddress parsed;
			if (address.Contains(':'))
			{
				if (!IPAddress.TryParse(address, out parsed) || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
				{
					return null;
				}

				return parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4().ToString() : parsed.ToString().ToLowerInvariant();
			}

			if (address.EndsWith(".", StringComparison.Ordinal))
			{
				address = address.Substring(0, address.Length - 1);
			}

			string[] labels = address.Split('.');
			if (!labels.All(IsNumericLabel))
			{
				return address.Length == 0 ? null : address.ToLowerInvariant();
			}

			if (labels.Length == 4 && labels.All(l => l.Length <= 3 && l.All(IsDecimalDigit) && (l.Length == 1 || l[0] != '0') && Int32.Parse(l, CultureInfo.InvariantCulture) <= 255))
			{
				return address;
			}

			if (IPAddress.TryParse(address, out parsed) && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
			{
				numericValue = parsed.ToString();
			}

			return null;
		}

		private static bool IsNumericLabel(string label)
		{
			if (label.Length > 2 && label.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
			{
				return label.Substring(2).All(Uri.IsHexDigit);
			}

			return label.Length > 0 && label.All(IsDecimalDigit);
		}

		private static bool IsDecimalDigit(char c)
		{
			return c >= '0' && c <= '9';
		}

		private sealed class AddressClaim
		{
			public string Raw { get; private set; }

			public string Canonical { get; private set; }

			/// <summary>Every form under which this address can collide with another claim.</summary>
			public HashSet<string> Keys { get; private set; }

			public AgentInfo Row { get; private set; }

			public FailoverRole Role { get; private set; }

			public string Name { get; private set; }

			public bool NameVerified { get; private set; }

			/// <summary>True for a physical host of a verified row; such a claim can become a target.</summary>
			public bool Physical { get; private set; }

			/// <summary>Description of a claim that is not a physical host; null for a physical host.</summary>
			public string Label { get; private set; }

			public static AddressClaim Create(string rawAddress, AgentInfo row, FailoverRole role, string name, bool nameVerified, bool physical, string label)
			{
				string raw = (rawAddress ?? String.Empty).Trim();
				string numericValue;
				string canonical = CanonicalAddress(raw, out numericValue);
				HashSet<string> keys = new HashSet<string>(StringComparer.Ordinal) { canonical ?? raw.ToLowerInvariant() };
				if (numericValue != null)
				{
					keys.Add(numericValue);
				}

				if (canonical == null && raw.Length > 0)
				{
					// Also collide with the decimal reading of a numeric address with leading zeros.
					string[] labels = raw.TrimEnd('.').Split('.');
					if (labels.Length == 4 && labels.All(l => l.Length > 0 && l.Length <= 10 && l.All(IsDecimalDigit)))
					{
						keys.Add(String.Join(".", labels.Select(l => Int64.Parse(l, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture))));
					}
				}

				return new AddressClaim { Raw = raw, Canonical = canonical, Keys = keys, Row = row, Role = role, Name = name, NameVerified = nameVerified, Physical = physical, Label = label };
			}

			public RegionalTarget ToTarget()
			{
				return new RegionalTarget { Address = Canonical ?? Raw, Role = Role, DmaId = Row.Id, ComputerName = Name, ComputerNameVerified = NameVerified };
			}

			/// <summary>True when another claim describes the same agent, role and physical pair (names are compared separately).</summary>
			public bool SameIdentity(AddressClaim other)
			{
				return Role == other.Role && Row.Id == other.Row.Id && Row.DataMinerGuid == other.Row.DataMinerGuid && Row.IsFailover == other.Row.IsFailover && PairKey() == other.PairKey();
			}

			/// <summary>True when another physical claim on the same address is an exact repeat of this one (same identity, name and name verification).</summary>
			public bool IsStrictDuplicate(AddressClaim other)
			{
				return other.Physical && other.Canonical == Canonical && SameIdentity(other) && NameVerified == other.NameVerified
					&& String.Equals((Name ?? String.Empty).Trim(), (other.Name ?? String.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
			}

			private string PairKey()
			{
				return Row.IsFailover ? String.Join("|", Row.FailoverRawIPs.Select(a => CanonicalAddress(a) ?? "?" + (a ?? String.Empty).Trim().ToLowerInvariant())) : String.Empty;
			}
		}
	}

	public enum ReadRoute
	{
		Remote,
		Local,
		Skipped,
	}

	public sealed class RoutedTarget
	{
		public RegionalTarget Target { get; set; }

		public ReadRoute Route { get; set; }

		public string Reason { get; set; }

		/// <summary>Validated WMI user name for a Remote route; a Remote route without one is never opened.</summary>
		public string UserName { get; set; }
	}

	/// <summary>
	/// A host is read through the local registry only when address, verified computer name, DMA ID and Failover role all match the
	/// execution host. A partial match is not read at all, to avoid attributing local values to another host (or vice versa).
	/// </summary>
	public static class LocalIdentityResolver
	{
		public static List<RoutedTarget> Route(IList<RegionalTarget> targets, AgentInfo localAgent, ICollection<string> localAddresses, string machineName, List<string> notes)
		{
			HashSet<string> addresses = new HashSet<string>((localAddresses ?? new string[0]).Select(a => RegionalTopologyBuilder.CanonicalAddress(a)).Where(a => a != null), StringComparer.OrdinalIgnoreCase);
			List<RoutedTarget> routed = new List<RoutedTarget>();
			List<RoutedTarget> localCandidates = new List<RoutedTarget>();
			FailoverRole expectedRole = FailoverRole.Standalone;
			if (localAgent != null && localAgent.IsFailover)
			{
				expectedRole = localAgent.FailoverIsBackup ? FailoverRole.Backup : FailoverRole.Main;
			}

			foreach (RegionalTarget target in targets ?? new RegionalTarget[0])
			{
				bool addressMatch = addresses.Contains(RegionalTopologyBuilder.CanonicalAddress(target.Address) ?? target.Address);
				// An unverified name (the DataMiner name reported for a Failover partner) may not be its Windows name, so it neither matches nor blocks.
								bool nameMatch = target.ComputerNameVerified && IsSameHostName(target.ComputerName, machineName);
				bool idMatch = localAgent != null && localAgent.IsTyped && target.DmaId == localAgent.Id;
				bool roleMatch = localAgent != null && localAgent.IsTyped && target.Role == expectedRole;
				RoutedTarget item = new RoutedTarget { Target = target, Route = ReadRoute.Remote };

				if (target.AddressAmbiguous)
				{
					item.Route = ReadRoute.Skipped;
					item.Reason = "not read: this address is reported for more than one host, so its values could not be attributed to one host.";
				}
				else if (addressMatch && nameMatch && idMatch && roleMatch)
				{
					item.Route = ReadRoute.Local;
					localCandidates.Add(item);
				}
				else if (addressMatch || nameMatch)
				{
					item.Route = ReadRoute.Skipped;
					item.Reason = String.Format(
						CultureInfo.InvariantCulture,
						"not read: host only partially matches the execution host (address {0}, computer name {1}, DMA ID {2}, Failover role {3}).",
						YesNo(addressMatch),
						target.ComputerNameVerified ? YesNo(nameMatch) : "unverified",
						YesNo(idMatch),
						YesNo(roleMatch));
				}

				routed.Add(item);
			}

			if (localCandidates.Count == 0)
			{
				notes.Add("The execution host ('" + machineName + "') was not identified as one of the DMA hosts.");
			}
			else if (localCandidates.Count > 1)
			{
				foreach (RoutedTarget item in localCandidates)
				{
					item.Route = ReadRoute.Skipped;
					item.Reason = "not read: more than one host matches the execution host.";
				}
			}

			return routed;
		}

		public static bool IsSameHostName(string a, string b)
		{
			if (String.IsNullOrWhiteSpace(a) || String.IsNullOrWhiteSpace(b))
			{
				return false;
			}

			return String.Equals(ShortName(a), ShortName(b), StringComparison.OrdinalIgnoreCase);
		}

		public static string ShortName(string name)
		{
			string trimmed = (name ?? String.Empty).Trim();
			IPAddress ignored;
			if (IPAddress.TryParse(trimmed, out ignored))
			{
				return trimmed;
			}

			int dot = trimmed.IndexOf('.');
			return dot > 0 ? trimmed.Substring(0, dot) : trimmed;
		}

		private static string YesNo(bool value)
		{
			return value ? "matches" : "differs";
		}
	}

	public sealed class RegistryReadException : Exception
	{
		public RegistryReadException(string message) : base(message)
		{
		}
	}

	public interface IRegistryStringReader : IDisposable
	{
		/// <summary>Reads a HKEY_LOCAL_MACHINE string value. Throws when the value is not available.</summary>
		string ReadString(string subKey, string valueName);
	}

	public sealed class LocalRegistryReader : IRegistryStringReader
	{
		private readonly RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

		public string ReadString(string subKey, string valueName)
		{
			using (RegistryKey key = hklm.OpenSubKey(subKey, false))
			{
				if (key == null)
				{
					throw new RegistryReadException("registry key not found");
				}

				object value = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
				if (value == null)
				{
					throw new RegistryReadException("registry value not found");
				}

				string text = value as string;
				if (text == null)
				{
					throw new RegistryReadException("registry value is not a string (" + key.GetValueKind(valueName) + ")");
				}

				return text;
			}
		}

		public void Dispose()
		{
			hklm.Dispose();
		}
	}

	/// <summary>Fixed command line of a helper process. It never contains host or credential data.</summary>
	public sealed class HelperCommand
	{
		public string FileName { get; set; }

		public string Arguments { get; set; }
	}

	public sealed class HelperRunResult
	{
		/// <summary>Non-secret reason why the process could not be started; null when it was started.</summary>
		public string StartError { get; set; }

		public int ProcessId { get; set; }

		public bool TimedOut { get; set; }

		public bool Exited { get; set; }

		public int? ExitCode { get; set; }

		/// <summary>Standard output, or null when it could not be collected completely.</summary>
		public string Output { get; set; }

		public bool OutputTooLarge { get; set; }

		public bool StopUnconfirmed { get; set; }

		/// <summary>
		/// Gets or sets a value indicating whether the request was completely written, flushed and closed, and standard output and standard error were both
		/// read to their end, within the single cleanup wait after the process exited. False by default, so a result that does not establish this never looks clean.
		/// </summary>
		public bool TransportSucceeded { get; set; }
	}

	/// <summary>
	/// Runs one owned helper process with a wall-clock limit. Input goes to standard input only; standard error is drained and discarded, never logged.
	/// On timeout only this process is terminated, through its own process handle (never by name, and without its child processes).
	/// Every wait is bounded, and a stream that still has a pending read or write is abandoned rather than closed, so cleanup cannot hang.
	/// </summary>
	public static class HelperProcessRunner
	{
		public const int MaxOutputChars = 64 * 1024;

		public static readonly TimeSpan CleanupWait = TimeSpan.FromSeconds(5);

		public static HelperRunResult Run(HelperCommand command, byte[] input, TimeSpan limit)
		{
			HelperRunResult result = new HelperRunResult();
			if (command == null || String.IsNullOrEmpty(command.FileName) || !Path.IsPathRooted(command.FileName))
			{
				result.StartError = "no absolute executable path";
				return result;
			}

			ProcessStartInfo startInfo = new ProcessStartInfo(command.FileName, command.Arguments ?? String.Empty)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				ErrorDialog = false,
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				StandardOutputEncoding = Encoding.ASCII,
				StandardErrorEncoding = Encoding.ASCII,
				WorkingDirectory = Path.GetDirectoryName(command.FileName),
			};

			Stopwatch stopwatch = Stopwatch.StartNew();
			Process process = new Process { StartInfo = startInfo };
			bool started = false;
			try
			{
				try
				{
					started = process.Start();
				}
				catch (Win32Exception ex)
				{
					result.StartError = "Win32 error " + ex.NativeErrorCode.ToString(CultureInfo.InvariantCulture);
					return result;
				}
				catch (Exception ex) when (!AutomationControlFlow.IsControlFlow(ex))
				{
					result.StartError = ex.GetType().Name;
					return result;
				}

				if (!started)
				{
					result.StartError = "the process was not started";
					return result;
				}

				result.ProcessId = process.Id;
				StreamReader stdout = process.StandardOutput;
				Stream stderr = process.StandardError.BaseStream;
				Stream stdin = process.StandardInput.BaseStream;
				Task<string> outputTask = ReadBoundedAsync(stdout, MaxOutputChars + 1);
				Task errorTask = stderr.CopyToAsync(Stream.Null);
				Task inputTask = WriteAndCloseAsync(stdin, input ?? new byte[0]);
				ObserveFaults(outputTask);
				ObserveFaults(errorTask);
				ObserveFaults(inputTask);

				if (!process.WaitForExit(RemainingMilliseconds(limit, stopwatch)))
				{
					result.TimedOut = true;
					Stop(process);
				}

				result.Exited = HasExited(process);
				if (result.Exited)
				{
					result.ExitCode = process.ExitCode;

					// One cleanup deadline for all streams: a faulted, cancelled or still pending request write or output read never counts as a clean transport.
					bool settled = WaitAllBounded(new[] { inputTask, outputTask, errorTask }, CleanupWait);
					result.TransportSucceeded = settled
						&& inputTask.Status == TaskStatus.RanToCompletion
						&& outputTask.Status == TaskStatus.RanToCompletion
						&& errorTask.Status == TaskStatus.RanToCompletion;
					if (outputTask.Status == TaskStatus.RanToCompletion)
					{
						result.Output = outputTask.Result;
						if (result.Output.Length > MaxOutputChars)
						{
							result.OutputTooLarge = true;
							result.Output = null;
						}
					}
				}

				CloseIfDone(outputTask, stdout);
				CloseIfDone(errorTask, stderr);
				return result;
			}
			finally
			{
				if (started && !HasExited(process))
				{
					Stop(process);
				}

				result.StopUnconfirmed = started && !HasExited(process);

				// In .NET Framework, Process.Dispose releases the process handle but does not close the redirected streams.
				process.Dispose();
			}
		}

		private static int RemainingMilliseconds(TimeSpan limit, Stopwatch stopwatch)
		{
			double remaining = (limit - stopwatch.Elapsed).TotalMilliseconds;
			return remaining <= 0 ? 0 : (int)Math.Min(remaining, Int32.MaxValue);
		}

		private static void Stop(Process process)
		{
			try
			{
				process.Kill();
			}
			catch (Win32Exception)
			{
				// Already terminating, or not allowed; confirmed below.
			}
			catch (InvalidOperationException)
			{
				// Already exited.
			}

			try
			{
				process.WaitForExit((int)CleanupWait.TotalMilliseconds);
			}
			catch (Exception ex) when (!AutomationControlFlow.IsControlFlow(ex))
			{
				// Confirmed by the caller through HasExited.
			}
		}

		private static bool HasExited(Process process)
		{
			try
			{
				return process.HasExited;
			}
			catch (Exception ex) when (!AutomationControlFlow.IsControlFlow(ex))
			{
				return false;
			}
		}

		private static bool WaitAllBounded(Task[] tasks, TimeSpan timeout)
		{
			try
			{
				return Task.WaitAll(tasks, timeout);
			}
			catch (AggregateException)
			{
				// Every task has completed; the faulted or cancelled ones are rejected through their status.
				return true;
			}
		}

		private static void ObserveFaults(Task task)
		{
			task.ContinueWith(t => t.Exception.Handle(e => true), TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
		}

		private static void CloseIfDone(Task task, IDisposable stream)
		{
			if (!task.IsCompleted)
			{
				return;
			}

			try
			{
				stream.Dispose();
			}
			catch (Exception ex) when (!AutomationControlFlow.IsControlFlow(ex))
			{
				// Best effort: the process has ended.
			}
		}

		private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
		{
			StringBuilder text = new StringBuilder();
			char[] buffer = new char[4096];
			int read;
			while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
			{
				int keep = Math.Min(read, maxChars - text.Length);
				if (keep > 0)
				{
					text.Append(buffer, 0, keep);
				}
			}

			return text.ToString();
		}

		private static async Task WriteAndCloseAsync(Stream stream, byte[] data)
		{
			try
			{
				await stream.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
				await stream.FlushAsync().ConfigureAwait(false);
			}
			finally
			{
				stream.Dispose();
			}
		}
	}

	/// <summary>
	/// Reads the three regional values of one remote host through read-only WMI (DCOM, root\default:StdRegProv.GetStringValue, packet privacy)
	/// from a short-lived local Windows PowerShell 5.1 process, so an unresponsive WMI call is bounded by stopping that process.
	/// The command line is fixed. Host, user name and password are only sent through standard input, as one line of Base64-encoded UTF-8 fields.
	/// The helper only returns the three known fields, StdRegProv return values and failure categories (exception type and codes), never messages.
	/// </summary>
	public sealed class WmiHelperRegistryReader : IRegistryStringReader
	{
		public const string Protocol = "SYNCCHECK-REGIONAL-1";

		public const string Method = "remote WMI (StdRegProv) via local Windows PowerShell";

		/// <summary>Stable, non-secret warning used when the helper exited cleanly but the request or output transport failed.</summary>
		public const string TransportFailedMessage = "not read: the request to the WMI helper was not delivered completely or its output was not read to its end, so its output was not used.";

		/// <summary>Single-quoted PowerShell only: the script is passed as one double-quoted command line argument.</summary>
		public const string WorkerScript =
			"$ErrorActionPreference='Stop';$P='" + Protocol + "';"
			+ "function SCEnc([string]$s){[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($s))}"
			+ "function SCDec([string]$s){(New-Object Text.UTF8Encoding($false,$true)).GetString([Convert]::FromBase64String($s))}"
			+ "function SCOut([string]$s){[Console]::Out.WriteLine($P+'|'+$s)}"
			+ "try{"
			+ "if($PSVersionTable.PSVersion.Major -lt 5){SCOut 'FATAL|PowerShellVersion';exit 3}"
			+ "$f=[Console]::In.ReadLine();"
			+ "if($f -eq $null){SCOut 'FATAL|NoInput';exit 3}"
			+ "$k=$f.IndexOf($P+'|');"
			+ "if($k -lt 0 -or $k -gt 3){SCOut 'FATAL|BadInput';exit 3}"
			+ "$a=$f.Substring($k).Split('|');$f=$null;"
			+ "if($a.Length -ne 4){SCOut 'FATAL|BadInput';exit 3}"
			+ "$h=SCDec $a[1];$u=SCDec $a[2];$t=[Uri]::CheckHostName($h);"
			+ "if($h -cne $h.Trim() -or -not($t -eq 'Dns' -or $t -eq 'IPv4' -or $t -eq 'IPv6')){SCOut 'FATAL|BadHost';exit 3}"
			+ "if([string]::IsNullOrWhiteSpace($u)){SCOut 'FATAL|NoUser';exit 3}"
			+ "$q=SCDec $a[3];$a=$null;$s=New-Object Security.SecureString;foreach($ch in $q.ToCharArray()){$s.AppendChar($ch)};$q=$null;$s.MakeReadOnly();"
			+ "$c=New-Object System.Management.Automation.PSCredential($u,$s);"
			+ "SCOut ('BEGIN|'+(SCEnc $h));$x=$false;"
			+ "foreach($i in @(@('LOCALE','" + RegionalSettingsReader.LanguageKey + "','" + RegionalSettingsReader.LanguageValue + "'),"
			+ "@('ACP','" + RegionalSettingsReader.CodePageKey + "','" + RegionalSettingsReader.CodePageValue + "'),"
			+ "@('TZ','" + RegionalSettingsReader.TimeZoneKey + "','" + RegionalSettingsReader.TimeZoneValue + "'))){"
			+ "if($x){SCOut ($i[0]+'|SKIP');continue}"
			+ "try{"
			+ "$r=Invoke-WmiMethod -ComputerName $h -Credential $c -Authentication PacketPrivacy -Impersonation Impersonate -Namespace 'root\\default' -Class StdRegProv -Name GetStringValue -ArgumentList ([uint32]2147483650),$i[1],$i[2];"
			+ "$v=[uint32]$r.ReturnValue;"
			+ "if($v -ne 0){SCOut ($i[0]+'|RV|'+$v)}elseif($r.sValue -eq $null){SCOut ($i[0]+'|NOVALUE')}else{SCOut ($i[0]+'|OK|'+(SCEnc ([string]$r.sValue)))}"
			+ "}catch{"
			+ "$x=$true;$e=$_.Exception;$w=0;"
			+ "if($e.GetType().FullName -eq 'System.Management.ManagementException'){$w=[int]$e.ErrorCode}"
			+ "SCOut ($i[0]+'|ERR|'+$e.GetType().Name+'|'+('{0:X8}' -f $e.HResult)+'|'+('{0:X8}' -f $w))"
			+ "}}"
			+ "SCOut 'END';[Console]::Out.Flush();exit 0"
			+ "}catch{SCOut ('FATAL|'+$_.Exception.GetType().Name);exit 4}";

		public static readonly TimeSpan PerHostLimit = TimeSpan.FromSeconds(60);

		private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

		private static readonly string[][] Fields =
		{
			new[] { "LOCALE", RegionalSettingsReader.LanguageKey, RegionalSettingsReader.LanguageValue },
			new[] { "ACP", RegionalSettingsReader.CodePageKey, RegionalSettingsReader.CodePageValue },
			new[] { "TZ", RegionalSettingsReader.TimeZoneKey, RegionalSettingsReader.TimeZoneValue },
		};

		private readonly Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);
		private readonly Dictionary<string, string> errors = new Dictionary<string, string>(StringComparer.Ordinal);

		private WmiHelperRegistryReader()
		{
		}

		/// <summary>Windows PowerShell 5.1 from the Windows system folder (no PATH search), with the fixed worker script.</summary>
		public static HelperCommand DefaultCommand()
		{
			string system = Environment.SystemDirectory;
			return new HelperCommand
			{
				FileName = String.IsNullOrEmpty(system) ? null : system.TrimEnd('\\') + @"\WindowsPowerShell\v1.0\powershell.exe",
				Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"" + WorkerScript + "\"",
			};
		}

		public static WmiHelperRegistryReader Open(HelperCommand command, string address, string userName, string password, TimeSpan limit)
		{
			if (String.IsNullOrEmpty(userName))
			{
				throw new RegistryReadException("not read: no validated user name; remote hosts are never read with the script's own process identity.");
			}

			if (address == null || address != address.Trim() || !AgentIdentity.IsValidHostAddress(address))
			{
				throw new RegistryReadException("not read: the host address is not valid.");
			}

			// Last check before credentials leave the process: only an address that can name one physical remote host is contacted.
			if (RegionalTopologyBuilder.GetEndpointProblem(address) != null)
			{
				throw new RegistryReadException("not read: the host address does not name one physical remote host, so no connection or credentials are sent to it.");
			}

			byte[] request = BuildRequest(address, userName, password);
			try
			{
				return FromRun(HelperProcessRunner.Run(command, request, limit), address, limit);
			}
			finally
			{
				Array.Clear(request, 0, request.Length);
			}
		}

		/// <summary>One ASCII line: protocol|Base64(UTF-8 host)|Base64(UTF-8 user name)|Base64(UTF-8 password).</summary>
		public static byte[] BuildRequest(string host, string userName, string password)
		{
			StringBuilder frame = new StringBuilder(Protocol);
			foreach (string part in new[] { host, userName, password ?? String.Empty })
			{
				byte[] utf8;
				try
				{
					utf8 = StrictUtf8.GetBytes(part);
				}
				catch (EncoderFallbackException)
				{
					throw new RegistryReadException("not read: the Username or Password is not valid Unicode text and cannot be passed to the WMI helper.");
				}

				frame.Append('|').Append(Convert.ToBase64String(utf8));
				Array.Clear(utf8, 0, utf8.Length);
			}

			frame.Append('\n');
			return Encoding.ASCII.GetBytes(frame.ToString());
		}

		/// <summary>
		/// Accepts only complete protocol lines for the expected host: BEGIN, each known field exactly once, END, and only when the helper exited by itself
		/// with exit code 0 and the transport succeeded (request delivered, output read to its end). Any other run or deviation discards the whole output,
		/// so a host is never reported as read after a process or transport failure. Start, size, FATAL, timeout and exit code diagnostics take precedence.
		/// </summary>
		public static WmiHelperRegistryReader FromRun(HelperRunResult run, string expectedHost, TimeSpan limit)
		{
			if (run.StartError != null)
			{
				throw new RegistryReadException("not read: Windows PowerShell could not be started (" + run.StartError + "); it must be installed and allowed to run for the account of the DataMiner service.");
			}

			if (run.OutputTooLarge)
			{
				throw Unexpected();
			}

			string incomplete = DescribeIncompleteRun(run, limit);
			if (run.Output == null)
			{
				throw new RegistryReadException(incomplete);
			}

			WmiHelperRegistryReader reader = new WmiHelperRegistryReader();
			bool begun = false;
			bool ended = false;
			int lastNewLine = run.Output.LastIndexOf('\n');
			bool unterminated = lastNewLine < run.Output.Length - 1;
			string[] lines = lastNewLine < 0 ? new string[0] : run.Output.Substring(0, lastNewLine).Split('\n');
			foreach (string rawLine in lines)
			{
				string line = rawLine.EndsWith("\r", StringComparison.Ordinal) ? rawLine.Substring(0, rawLine.Length - 1) : rawLine;
				if (ended)
				{
					// Nothing, not even an empty line, may follow END.
					throw Unexpected();
				}

				if (line.Length == 0)
				{
					continue;
				}

				if (!line.StartsWith(Protocol + "|", StringComparison.Ordinal))
				{
					throw Unexpected();
				}

				string[] parts = line.Substring(Protocol.Length + 1).Split('|');
				string kind = parts[0];
				if (kind == "FATAL")
				{
					if (parts.Length == 2 && IsToken(parts[1]))
					{
						throw new RegistryReadException("not read: the WMI helper stopped before reading this host (" + parts[1] + "); Windows PowerShell may be restricted on the execution host (for example by AppLocker or constrained language mode).");
					}

					throw Unexpected();
				}

				if (kind == "BEGIN")
				{
					if (begun || parts.Length != 2)
					{
						throw Unexpected();
					}

					if (!String.Equals(Decode(parts[1]), expectedHost, StringComparison.Ordinal))
					{
						throw new RegistryReadException("not read: the WMI helper output does not belong to this host, so it was not used.");
					}

					begun = true;
				}
				else if (kind == "END")
				{
					if (!begun || parts.Length != 1)
					{
						throw Unexpected();
					}

					ended = true;
				}
				else if (!begun || !Fields.Any(f => f[0] == kind) || reader.values.ContainsKey(kind) || reader.errors.ContainsKey(kind) || !reader.TryAddField(kind, parts))
				{
					throw Unexpected();
				}
			}

			bool cleanExit = run.Exited && !run.TimedOut && !run.StopUnconfirmed && run.ExitCode == 0;
			if (!cleanExit)
			{
				throw new RegistryReadException(incomplete);
			}

			// A clean exit with sender-supplied output is not enough: the request must have been consumed and the output streams read to their end.
			if (!run.TransportSucceeded)
			{
				throw new RegistryReadException(TransportFailedMessage);
			}

			// A clean exit only counts when every byte belongs to a complete line: an unterminated tail is partial or appended output.
			if (unterminated)
			{
				throw Unexpected();
			}

			if (!begun || !ended)
			{
				throw new RegistryReadException(incomplete);
			}

			if (Fields.Any(f => !reader.values.ContainsKey(f[0]) && !reader.errors.ContainsKey(f[0])))
			{
				throw Unexpected();
			}

			return reader;
		}

		public static string DescribeReturnValue(uint returnValue)
		{
			switch (returnValue)
			{
				case 1:
					return "registry value not found (StdRegProv ReturnValue 1)";
				case 2:
					return "registry key or value not found (StdRegProv ReturnValue 2)";
				case 5:
					return "access denied (StdRegProv ReturnValue 5)";
				default:
					return "StdRegProv ReturnValue " + returnValue.ToString(CultureInfo.InvariantCulture) + " (0x" + returnValue.ToString("X", CultureInfo.InvariantCulture) + ")";
			}
		}

		public string ReadString(string subKey, string valueName)
		{
			string[] field = Fields.FirstOrDefault(f => String.Equals(f[1], subKey, StringComparison.OrdinalIgnoreCase) && String.Equals(f[2], valueName, StringComparison.OrdinalIgnoreCase));
			if (field == null)
			{
				throw new RegistryReadException("not read: the WMI helper does not read this value");
			}

			string value;
			if (values.TryGetValue(field[0], out value))
			{
				return value;
			}

			throw new RegistryReadException(errors[field[0]]);
		}

		public void Dispose()
		{
			// The helper process has already been stopped and released by HelperProcessRunner.
		}

		private static string DescribeIncompleteRun(HelperRunResult run, TimeSpan limit)
		{
			if (run.TimedOut)
			{
				return "not read: the WMI helper did not finish within " + Math.Ceiling(limit.TotalSeconds).ToString(CultureInfo.InvariantCulture) + 				" seconds and was stopped, so its output was not used"
					+ (run.StopUnconfirmed ? " (its process could not be confirmed stopped)." : ".");
			}

			if (run.Output == null)
			{
				return "not read: the output of the WMI helper could not be collected.";
			}

			return "not read: the WMI helper did not complete successfully (exit code " + (run.ExitCode.HasValue ? run.ExitCode.Value.ToString(CultureInfo.InvariantCulture) : "unknown") + "), so its output was not used.";
		}

		private static RegistryReadException Unexpected()
		{
			return new RegistryReadException("not read: the WMI helper returned unexpected output, so it was not used.");
		}

		private static string Decode(string base64)
		{
			try
			{
				return StrictUtf8.GetString(Convert.FromBase64String(base64));
			}
			catch (FormatException)
			{
				return null;
			}
			catch (ArgumentException)
			{
				// DecoderFallbackException: not valid UTF-8.
				return null;
			}
		}

		private static bool IsToken(string text)
		{
			return text.Length > 0 && text.Length <= 100 && Char.IsLetter(text[0]) && text.All(c => c < 128 && (Char.IsLetterOrDigit(c) || c == '_' || c == '.'));
		}

		private static bool IsHex8(string text)
		{
			return text.Length == 8 && text.All(Uri.IsHexDigit);
		}

		private static string DescribeKnownCode(string hex)
		{
			switch (hex.ToUpperInvariant())
			{
				case "800706BA":
					return "RPC server unavailable: the host is unreachable or a firewall blocks remote WMI/DCOM";
				case "800706BE":
					return "the remote procedure call failed";
				case "80070005":
				case "80041003":
					return "access denied: the account needs local Administrator rights and remote WMI/DCOM access; for a local account, remote UAC must allow it";
				case "8007052E":
					return "logon failure: unknown user name or bad password";
				case "80041064":
					return "user credentials cannot be used for local connections";
				default:
					return null;
			}
		}

		private bool TryAddField(string kind, string[] parts)
		{
			if (parts.Length < 2)
			{
				return false;
			}

			switch (parts[1])
			{
				case "OK":
					string value = parts.Length == 3 ? Decode(parts[2]) : null;
					if (value == null)
					{
						return false;
					}

					values[kind] = value;
					return true;
				case "RV":
					uint returnValue;
					if (parts.Length != 3 || !UInt32.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out returnValue))
					{
						return false;
					}

					errors[kind] = DescribeReturnValue(returnValue);
					return true;
				case "NOVALUE":
					errors[kind] = "StdRegProv returned no string value";
					return parts.Length == 2;
				case "SKIP":
					errors[kind] = "not read: an earlier WMI call to this host failed";
					return parts.Length == 2;
				case "ERR":
					if (parts.Length != 5 || !IsToken(parts[2]) || !IsHex8(parts[3]) || !IsHex8(parts[4]))
					{
						return false;
					}

					string known = (parts[4] == "00000000" ? null : DescribeKnownCode(parts[4])) ?? DescribeKnownCode(parts[3]);
					errors[kind] = "WMI call failed: " + parts[2] + " 0x" + parts[3].ToUpperInvariant()
						+ (parts[4] == "00000000" ? String.Empty : ", WMI status 0x" + parts[4].ToUpperInvariant())
						+ (known == null ? String.Empty : " (" + known + ")");
					return true;
				default:
					return false;
			}
		}
	}

	/// <summary>
	/// Maps the parsed Username parameter to the WMI user name for one remote host. Validation happens before any host is contacted;
	/// a missing or malformed Username never falls back to the script's process identity.
	/// </summary>
	public static class WmiCredentialFormatter
	{
		private static readonly char[] InvalidAccountChars = { '"', '/', '\\', '[', ']', ':', ';', '|', '=', ',', '+', '*', '?', '<', '>' };
		private static readonly char[] InvalidComputerNameChars = { '"', '/', '\\', '[', ']', ':', ';', '|', '=', ',', '+', '*', '?', '<', '>', '.', ' ' };

		/// <summary>Returns null when the parsed Username can be sent to a remote host, otherwise why it cannot.</summary>
		public static string GetUserNameProblem(string domain, string user)
		{
			if (String.IsNullOrWhiteSpace(user))
			{
				return "no Username was supplied, and remote hosts are never read with the script's own process identity";
			}

			if (HasInvalidChars(user, InvalidAccountChars))
			{
				return "the Username contains characters that are not valid in a Windows account name";
			}

			int at = user.IndexOf('@');
			if (at >= 0)
			{
				if (!String.IsNullOrEmpty(domain))
				{
					return "the Username combines a DOMAIN\\ prefix with a user@domain name, so its authority is ambiguous";
				}

				if (at == 0 || at == user.Length - 1 || user.IndexOf('@', at + 1) >= 0)
				{
					return "the Username is not a valid user@domain name";
				}

				return null;
			}

			if (!String.IsNullOrEmpty(domain) && (String.IsNullOrWhiteSpace(domain) || HasInvalidChars(domain, InvalidAccountChars) || domain.IndexOf('@') >= 0))
			{
				return "the domain part of the Username is not valid";
			}

			return null;
		}

		/// <summary>
		/// DOMAIN\user and user@domain are passed unchanged. A local account (no domain) is qualified with the target's own Windows computer name,
		/// and only when that name was reported by the host itself; otherwise the host is not read rather than guessing the account authority.
		/// </summary>
		public static bool TryBuildUserName(string domain, string user, RegionalTarget target, out string userName, out string reason)
		{
			userName = null;
			reason = GetUserNameProblem(domain, user);
			if (reason != null)
			{
				return false;
			}

			if (!String.IsNullOrEmpty(domain))
			{
				userName = domain + "\\" + user;
				return true;
			}

			if (user.IndexOf('@') >= 0)
			{
				userName = user;
				return true;
			}

			if (target == null || !target.ComputerNameVerified)
			{
				string whose = target == null ? "this host's" : target.Role == FailoverRole.Backup ? "the backup's" : target.Role == FailoverRole.Main ? "the main's" : "this host's";
				reason = "SyncCheck could not verify " + whose + " Windows computer name for the local account. Use DOMAIN\\user or user@domain";
				return false;
			}

			string name = (target.ComputerName ?? String.Empty).Trim();
			IPAddress ignored;
			if (name.Length == 0 || name.Length > 15 || HasInvalidChars(name, InvalidComputerNameChars) || IPAddress.TryParse(name, out ignored))
			{
				reason = "a local account needs the host's Windows computer name, but the reported name '" + name + "' is not a plain Windows computer name; use DOMAIN\\user or user@domain to read this host";
				return false;
			}

			userName = name + "\\" + user;
			return true;
		}

		/// <summary>Assigns a user name to every Remote route; routes without a valid user name are changed to Skipped.</summary>
		public static void AssignCredentials(IList<RoutedTarget> routed, string domain, string user)
		{
			foreach (RoutedTarget item in routed)
			{
				if (item.Route != ReadRoute.Remote)
				{
					continue;
				}

				string userName;
				string reason;
				if (TryBuildUserName(domain, user, item.Target, out userName, out reason))
				{
					item.UserName = userName;
				}
				else
				{
					item.Route = ReadRoute.Skipped;
					item.UserName = null;
					item.Reason = "not read: " + reason + ".";
				}
			}
		}

		private static bool HasInvalidChars(string text, char[] invalid)
		{
			return text.IndexOfAny(invalid) >= 0 || text.Any(Char.IsControl);
		}
	}

	public sealed class RegionalObservation
	{
		public RegionalTarget Target { get; set; }

		public string Method { get; set; }

		/// <summary>Gets or sets a value indicating whether the host was skipped before any connection was opened; HostError then holds the reason.</summary>
		public bool Skipped { get; set; }

		public string HostError { get; set; }

		public string LocaleRaw { get; set; }

		public int? Lcid { get; set; }

		public string LocaleName { get; set; }

		public string LocaleError { get; set; }

		public string AcpRaw { get; set; }

		public int? Acp { get; set; }

		public string AcpError { get; set; }

		public string TimeZoneId { get; set; }

		public string TimeZoneError { get; set; }

		public string CleanupError { get; set; }
	}

	public static class RegionalSettingsReader
	{
		public const string LanguageKey = @"SYSTEM\CurrentControlSet\Control\Nls\Language";
		public const string LanguageValue = "Default";
		public const string CodePageKey = @"SYSTEM\CurrentControlSet\Control\Nls\CodePage";
		public const string CodePageValue = "ACP";
		public const string TimeZoneKey = @"SYSTEM\CurrentControlSet\Control\TimeZoneInformation";
		public const string TimeZoneValue = "TimeZoneKeyName";

		public static RegionalObservation Read(RegionalTarget target, string method, IRegistryStringReader reader)
		{
			RegionalObservation observation = new RegionalObservation { Target = target, Method = method };
			string raw;
			string error;

			if (TryRead(reader, LanguageKey, LanguageValue, out raw, out error))
			{
				observation.LocaleRaw = raw;
				int lcid;
				if (TryParseLcid(raw, out lcid))
				{
					observation.Lcid = lcid;
					observation.LocaleName = ResolveCultureName(lcid);
				}
				else
				{
					observation.LocaleError = "unexpected value '" + raw + "' (hexadecimal LCID expected)";
				}
			}
			else
			{
				observation.LocaleError = error;
			}

			if (TryRead(reader, CodePageKey, CodePageValue, out raw, out error))
			{
				observation.AcpRaw = raw;
				int acp;
				if (TryParseCodePage(raw, out acp))
				{
					observation.Acp = acp;
				}
				else
				{
					observation.AcpError = "unexpected value '" + raw + "' (decimal code page expected)";
				}
			}
			else
			{
				observation.AcpError = error;
			}

			if (TryRead(reader, TimeZoneKey, TimeZoneValue, out raw, out error))
			{
				string zone = ParseTimeZoneId(raw);
				if (zone != null)
				{
					observation.TimeZoneId = zone;
				}
				else
				{
					observation.TimeZoneError = "empty value";
				}
			}
			else
			{
				observation.TimeZoneError = error;
			}

			return observation;
		}

		/// <summary>Nls\Language\Default holds the system locale as a hexadecimal LCID, e.g. "0409".</summary>
		public static bool TryParseLcid(string raw, out int lcid)
		{
			lcid = 0;
			string text = (raw ?? String.Empty).Trim();
			if (text.Length == 0 || text.Length > 8 || !text.All(Uri.IsHexDigit))
			{
				return false;
			}

			int value;
			if (!Int32.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value) || value <= 0)
			{
				return false;
			}

			lcid = value;
			return true;
		}

		/// <summary>Nls\CodePage\ACP holds the ANSI code page as a decimal number, e.g. "1252" or "65001" (UTF-8).</summary>
		public static bool TryParseCodePage(string raw, out int codePage)
		{
			codePage = 0;
			int value;
			if (!Int32.TryParse((raw ?? String.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) || value <= 0 || value > 65535)
			{
				return false;
			}

			codePage = value;
			return true;
		}

		public static string ParseTimeZoneId(string raw)
		{
			if (raw == null)
			{
				return null;
			}

			int nul = raw.IndexOf('\0');
			string text = (nul >= 0 ? raw.Substring(0, nul) : raw).Trim();
			return text.Length == 0 ? null : text;
		}

		public static string ResolveCultureName(int lcid)
		{
			try
			{
				string name = CultureInfo.GetCultureInfo(lcid).Name;
				return String.IsNullOrEmpty(name) ? null : name;
			}
			catch (CultureNotFoundException)
			{
				return null;
			}
			catch (ArgumentOutOfRangeException)
			{
				return null;
			}
		}

		public static string FormatLcid(int lcid)
		{
			return "0x" + lcid.ToString("X4", CultureInfo.InvariantCulture);
		}

		private static bool TryRead(IRegistryStringReader reader, string subKey, string valueName, out string raw, out string error)
		{
			raw = null;
			error = null;
			try
			{
				raw = reader.ReadString(subKey, valueName);
				return true;
			}
			catch (Exception ex) when (!AutomationControlFlow.IsControlFlow(ex))
			{
				error = ex is RegistryReadException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
				return false;
			}
		}
	}

	public static class RegionalSettingsCollector
	{
		public static List<RegionalObservation> ReadAll(
			IList<RoutedTarget> routed,
			Func<IRegistryStringReader> openLocal,
			Func<RoutedTarget, IRegistryStringReader> openRemote,
			Func<TimeSpan> elapsed,
			TimeSpan budget)
		{
			List<RegionalObservation> observations = new List<RegionalObservation>();
			foreach (RoutedTarget item in routed)
			{
				if (item.Route == ReadRoute.Skipped)
				{
					observations.Add(new RegionalObservation { Target = item.Target, Method = "not read", Skipped = true, HostError = item.Reason });
					continue;
				}

				if (item.Route == ReadRoute.Remote && String.IsNullOrEmpty(item.UserName))
				{
					observations.Add(new RegionalObservation { Target = item.Target, Method = "not read", Skipped = true, HostError = "not read: no validated user name for this host." });
					continue;
				}

				string method = item.Route == ReadRoute.Local ? "local registry" : WmiHelperRegistryReader.Method;
				if (elapsed() > budget)
				{
					observations.Add(new RegionalObservation { Target = item.Target, Method = method, HostError = "not read: the preflight time budget of " + budget.TotalMinutes.ToString(CultureInfo.InvariantCulture) + " minutes was used up." });
					continue;
				}

				IRegistryStringReader reader;
				try
				{
					reader = item.Route == ReadRoute.Local ? openLocal() : openRemote(item);
				}
				catch (RegistryReadException ex)
				{
					observations.Add(new RegionalObservation { Target = item.Target, Method = method, HostError = ex.Message });
					continue;
				}
				catch (Exception ex) when (!AutomationControlFlow.IsControlFlow(ex))
				{
					observations.Add(new RegionalObservation { Target = item.Target, Method = method, HostError = "connection failed: " + ex.GetType().Name + ": " + ex.Message });
					continue;
				}

				RegionalObservation observation = null;
				try
				{
					observation = RegionalSettingsReader.Read(item.Target, method, reader);
				}
				catch (Exception ex) when (!AutomationControlFlow.IsControlFlow(ex))
				{
					observation = new RegionalObservation { Target = item.Target, Method = method, HostError = "read failed: " + ex.GetType().Name + ": " + ex.Message };
				}
				finally
				{
					string cleanupError = Close(reader);
					if (observation != null)
					{
						observation.CleanupError = cleanupError;
					}
				}

				observations.Add(observation);
			}

			return observations;
		}

		private static string Close(IRegistryStringReader reader)
		{
			try
			{
				if (reader != null)
				{
					reader.Dispose();
				}

				return null;
			}
			catch (Exception ex) when (!AutomationControlFlow.IsControlFlow(ex))
			{
				return "closing the connection failed: " + ex.GetType().Name + ": " + ex.Message;
			}
		}
	}

	/// <summary>
	/// Compares the observed values across hosts. Values are only called identical when every host in scope supplied one.
	/// </summary>
	public static class RegionalComparison
	{
		public static List<string> Compare(IList<RegionalObservation> observations)
		{
			return Compare(observations, 0);
		}

		/// <param name="observations">The observations of the hosts that were in scope.</param>
		/// <param name="uncoveredHosts">Expected hosts that were not in scope; when non-zero, no field is ever reported as matching everywhere.</param>
		public static List<string> Compare(IList<RegionalObservation> observations, int uncoveredHosts)
		{
			List<string> lines = new List<string>();
			CompareField(lines, "System locale", observations, uncoveredHosts, o => o.Lcid.HasValue ? RegionalSettingsReader.FormatLcid(o.Lcid.Value) : null, StringComparer.Ordinal);
			CompareField(lines, "ANSI code page", observations, uncoveredHosts, o => o.Acp.HasValue ? o.Acp.Value.ToString(CultureInfo.InvariantCulture) : null, StringComparer.Ordinal);
			CompareField(lines, "Time zone ID", observations, uncoveredHosts, o => o.TimeZoneId, StringComparer.OrdinalIgnoreCase);
			return lines;
		}

		public static string ShortLabel(RegionalTarget target)
		{
			return target.Role.ToString().ToUpperInvariant() + " '" + (String.IsNullOrEmpty(target.ComputerName) ? "?" : target.ComputerName) + "' => " + target.Address;
		}

		private static void CompareField(List<string> lines, string field, IList<RegionalObservation> observations, int uncoveredHosts, Func<RegionalObservation, string> value, IEqualityComparer<string> comparer)
		{
			List<RegionalObservation> available = new List<RegionalObservation>();
			List<RegionalObservation> unavailable = new List<RegionalObservation>();
			foreach (RegionalObservation o in observations)
			{
				if (o.HostError == null && value(o) != null)
				{
					available.Add(o);
				}
				else
				{
					unavailable.Add(o);
				}
			}

			string notCovered = uncoveredHosts <= 0 ? null : uncoveredHosts.ToString(CultureInfo.InvariantCulture) + " expected host(s) not covered (see TOPOLOGY WARNING)";
			if (observations.Count == 0)
			{
				lines.Add("WARNING: " + field + ": no hosts in scope; nothing was compared" + (notCovered == null ? "." : "; " + notCovered + "."));
				return;
			}

			if (available.Count == 0)
			{
				lines.Add("WARNING: " + field + ": not available on any host; nothing was compared" + (notCovered == null ? "." : "; " + notCovered + "."));
				return;
			}

			var groups = available.GroupBy(value, comparer).ToList();
			List<string> gaps = new List<string>();
			if (unavailable.Count > 0)
			{
				gaps.Add("not verified on " + unavailable.Count.ToString(CultureInfo.InvariantCulture) + " host(s): " + String.Join(", ", unavailable.Select(o => ShortLabel(o.Target))));
			}

			if (notCovered != null)
			{
				gaps.Add(notCovered);
			}

			string notVerified = gaps.Count == 0 ? null : String.Join("; ", gaps);

			if (groups.Count == 1)
			{
				string shown = String.Join(" / ", groups[0].Select(value).Distinct(StringComparer.Ordinal));
				if (notVerified != null)
				{
					lines.Add("WARNING: " + field + ": " + shown + " on " + available.Count.ToString(CultureInfo.InvariantCulture) + " host(s); " + notVerified + ".");
				}
				else if (available.Count == 1)
				{
					lines.Add("OK: " + field + ": " + shown + " (single host in scope; nothing to compare).");
				}
				else
				{
					lines.Add("OK: " + field + ": identical on all " + available.Count.ToString(CultureInfo.InvariantCulture) + " hosts (" + shown + ").");
				}

				return;
			}

			lines.Add("WARNING: " + field + " differs between hosts:");
			foreach (var group in groups)
			{
				string shown = String.Join(" / ", group.Select(value).Distinct(StringComparer.Ordinal));
				lines.Add("    " + shown + ": " + String.Join(", ", group.Select(o => ShortLabel(o.Target))));
			}

			if (notVerified != null)
			{
				lines.Add("WARNING: " + field + ": " + notVerified + ".");
			}
		}
	}

	public static class RegionalReport
	{
		public static List<string> Format(RegionalTopology topology, IList<RegionalObservation> observations, IList<string> routingNotes)
		{
			List<string> lines = new List<string>();
			List<string> body = new List<string>();

			foreach (RegionalObservation o in observations)
			{
				string method = o.Method ?? "an unknown method";
				bool anyFieldRead = o.Lcid.HasValue || o.Acp.HasValue || o.TimeZoneId != null;
				body.Add("[" + o.Target.Label + "]" + (o.Skipped ? string.Empty : o.HostError != null || !anyFieldRead ? " not read via " + method : " read via " + method));
				foreach (string alias in o.Target.AlsoReportedAs)
				{
					body.Add("    WARNING: this address is also reported as " + alias + ".");
				}

				if (o.CleanupError != null)
				{
					body.Add("    WARNING: " + o.CleanupError);
				}

				if (o.Skipped)
				{
					body.Add("    WARNING: Regional settings not checked. " + DescribeSkipReason(o.HostError));
					continue;
				}

				if (o.HostError != null)
				{
					body.Add("    WARNING: " + o.HostError);
					continue;
				}

				body.Add(o.Lcid.HasValue
					? "    System locale: " + RegionalSettingsReader.FormatLcid(o.Lcid.Value) + " (" + (o.LocaleName ?? "name not resolvable") + ", name resolved on the execution host)"
					: "    WARNING: System locale unavailable: " + o.LocaleError);
				body.Add(o.Acp.HasValue
					? "    ANSI code page: " + o.Acp.Value.ToString(CultureInfo.InvariantCulture) + (o.Acp.Value == 65001 ? " (UTF-8)" : String.Empty)
					: "    WARNING: ANSI code page unavailable: " + o.AcpError);
				body.Add(o.TimeZoneId != null
					? "    Time zone ID: " + o.TimeZoneId
					: "    WARNING: Time zone ID unavailable: " + o.TimeZoneError);
			}

			body.AddRange(RegionalComparison.Compare(observations, topology.UncoveredHosts.Count));
			foreach (string issue in topology.Issues)
			{
				body.Add("TOPOLOGY WARNING: " + issue);
			}

			if (topology.UncoveredHosts.Count > 0)
			{
				body.Add("TOPOLOGY WARNING: not covered: " + String.Join("; ", topology.UncoveredHosts) + ".");
			}

			foreach (string note in topology.Notes.Concat(routingNotes))
			{
				body.Add("Note: " + note);
			}

			int warnings = body.Count(l => l.TrimStart().StartsWith("WARNING", StringComparison.Ordinal) || l.StartsWith("TOPOLOGY WARNING", StringComparison.Ordinal));
			lines.Add("Regional settings: " + warnings.ToString(CultureInfo.InvariantCulture) + " warning(s). Warnings do not stop the sync check and nothing is changed on any host.");
			lines.Add("These are configured values; a pending reboot can leave live settings different.");
			lines.AddRange(body);
			return lines;
		}

		private static string DescribeSkipReason(string reason)
		{
			const string Prefix = "not read: ";
			string text = (reason ?? string.Empty).Trim();
			if (text.StartsWith(Prefix, StringComparison.Ordinal))
			{
				text = text.Substring(Prefix.Length).Trim();
			}

			if (text.Length == 0)
			{
				return "No reason was recorded.";
			}

			return char.ToUpperInvariant(text[0]) + text.Substring(1) + (text.EndsWith(".", StringComparison.Ordinal) ? string.Empty : ".");
		}
	}

	/// <summary>
	/// Runs the Swarming gate and, when allowed, the regional settings preflight. Nothing here starts the sync check itself.
	/// </summary>
	public sealed class SyncCheckPreflight
	{
		public static readonly TimeSpan RegionalBudget = TimeSpan.FromMinutes(10);

		/// <summary>Less than this is not enough to start PowerShell and complete a WMI connection, so no helper is started.</summary>
		public static readonly TimeSpan MinimumRemoteTime = TimeSpan.FromSeconds(15);

		public SwarmingGateResult Swarming { get; private set; }

		public DMSMessage[] DataMinerInfoRows { get; private set; }

		public bool AllowsSyncCheck
		{
			get { return Swarming.AllowsSyncCheck; }
		}

		public string OperatorMessage
		{
			get { return Swarming.OperatorMessage; }
		}

		public static SyncCheckPreflight Execute(ScriptData scriptdata, string domain, string user, string password)
		{
			DMSMessage[] localRows;
			DMSMessage[] clusterRows;
			InfoQueryResult local = InfoQueryResult.Query(() => Engine.SLNet.SendMessage(new GetInfoMessage(InfoType.LocalDataMinerInfo)), out localRows);
			InfoQueryResult cluster = InfoQueryResult.Query(() => Engine.SLNet.SendMessage(new GetInfoMessage(InfoType.DataMinerInfo)), out clusterRows);

			SyncCheckPreflight preflight = new SyncCheckPreflight
			{
				Swarming = SwarmingGate.Evaluate(local, cluster),
				DataMinerInfoRows = clusterRows,
			};

			SwarmingGateResult gate = preflight.Swarming;
			RecordSwarmingGate(scriptdata, gate);
			if (!gate.AllowsSyncCheck)
			{
				return preflight;
			}

			try
			{
				RunRegionalPreflight(scriptdata, cluster.Rows, gate.LocalAgent, domain, user, password);
			}
			catch (Exception ex) when (!AutomationControlFlow.IsControlFlow(ex))
			{
				scriptdata.AddPreflight("WARNING: the regional settings preflight stopped unexpectedly (" + ex.GetType().Name + ": " + ex.Message + "); regional settings were not (fully) verified. The sync check continues.");
			}

			return preflight;
		}

		/// <summary>
		/// Adds the Swarming gate outcome to the report. When Swarming is enabled the reason is only reported in ERRORS, not as a PREFLIGHT detail line.
		/// When the gate blocks the sync check, the status, operator message and ERRORS entry are recorded as well.
		/// </summary>
		/// <param name="scriptdata">Receives the PREFLIGHT lines, status and ERRORS entry.</param>
		/// <param name="gate">Swarming gate outcome to report.</param>
		public static void RecordSwarmingGate(ScriptData scriptdata, SwarmingGateResult gate)
		{
			scriptdata.AddPreflight("Swarming status: " + gate.Status.ToString().ToUpperInvariant() + " (source: " + gate.Source + ")");
			if (gate.Status != SwarmingStatus.Enabled)
			{
				scriptdata.AddPreflight("Swarming detail: " + gate.Reason);
			}

			foreach (string note in gate.Notes)
			{
				scriptdata.AddPreflight("Swarming note: " + note);
			}

			if (!gate.AllowsSyncCheck)
			{
				scriptdata.SyncCheckStatus = gate.Status == SwarmingStatus.Enabled ? ScriptData.StatusSkippedSwarming : ScriptData.StatusNotStartedSwarmingUnknown;
				scriptdata.AddPreflight(gate.OperatorMessage);
				scriptdata.AddError("SYNC CHECK NOT PERFORMED: " + gate.OperatorMessage + " " + gate.Reason);
			}
		}

		private static void RunRegionalPreflight(ScriptData scriptdata, IList<AgentInfo> clusterRows, AgentInfo localAgent, string domain, string user, string password)
		{
			RegionalTopology topology = RegionalTopologyBuilder.Build(clusterRows);
			List<string> routingNotes = new List<string>();
			HashSet<string> localAddresses = GetLocalAddresses(routingNotes);
			List<RoutedTarget> routed = LocalIdentityResolver.Route(topology.Targets, localAgent, localAddresses, Environment.MachineName, routingNotes);
			WmiCredentialFormatter.AssignCredentials(routed, domain, user);

			Stopwatch stopwatch = Stopwatch.StartNew();
			HelperCommand helper = WmiHelperRegistryReader.DefaultCommand();
			List<RegionalObservation> observations = RegionalSettingsCollector.ReadAll(
				routed,
				() => new LocalRegistryReader(),
				item => WmiHelperRegistryReader.Open(helper, item.Target.Address, item.UserName, password, RemoteLimit(stopwatch.Elapsed)),
				() => stopwatch.Elapsed,
				RegionalBudget);

			foreach (string line in RegionalReport.Format(topology, observations, routingNotes))
			{
				scriptdata.AddPreflight(line);
			}
		}

		/// <summary>The helper limit for the next remote host: the per-host limit, clamped to what is left of the preflight budget.</summary>
		public static TimeSpan RemoteLimit(TimeSpan elapsed)
		{
			TimeSpan remaining = RegionalBudget - elapsed;
			if (remaining < MinimumRemoteTime)
			{
				throw new RegistryReadException("not read: the preflight time budget of " + RegionalBudget.TotalMinutes.ToString(CultureInfo.InvariantCulture) + " minutes was used up.");
			}

			return remaining < WmiHelperRegistryReader.PerHostLimit ? remaining : WmiHelperRegistryReader.PerHostLimit;
		}

		private static HashSet<string> GetLocalAddresses(List<string> notes)
		{
			HashSet<string> addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			try
			{
				foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
				{
					foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
					{
						addresses.Add(unicast.Address.ToString());
					}
				}
			}
			catch (NetworkInformationException ex)
			{
				notes.Add("Local network addresses could not be listed (" + ex.Message + "); the execution host cannot be identified.");
			}

			return addresses;
		}
	}
}