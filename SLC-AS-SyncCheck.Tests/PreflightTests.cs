namespace SLC_AS_SyncCheck.Tests
{
	using System;
	using System.Collections;
	using System.Collections.Generic;
	using System.Globalization;
	using System.IO;
	using System.Linq;
	using System.Reflection;
	using Microsoft.VisualStudio.TestTools.UnitTesting;
	using Skyline.Automation.Testing;
	using Skyline.DataMiner.Net.Messages;

	[TestClass]
	public class SwarmingGateTests
	{
		[TestMethod]
		public void Evaluate_LocalEnabled_ReturnsEnabledWithExactMessage()
		{
			var result = SwarmingGate.Evaluate(Query(Agent(1, "DMA1", swarming: true)), Query(Agent(1, "DMA1", swarming: true)));

			Assert.AreEqual(SwarmingStatus.Enabled, result.Status);
			Assert.IsFalse(result.AllowsSyncCheck);
			Assert.AreEqual("Sync Check is not intended for use on DataMiner Systems with Swarming enabled.", result.OperatorMessage);
		}

		[TestMethod]
		public void Evaluate_LocalEnabledAndClusterUnavailable_StillEnabled()
		{
			var result = SwarmingGate.Evaluate(Query(Agent(1, "DMA1", swarming: true)), new InfoQueryResult { Error = "boom" });

			Assert.AreEqual(SwarmingStatus.Enabled, result.Status);
		}

		[TestMethod]
		public void Evaluate_LocalDisabledAndConnectedAgentsAgree_ReturnsDisabled()
		{
			var stale = Agent(2, "DMA2", swarming: true);
			stale.IsConnectionNormal = false;
			stale.ConnectionState = "Disconnected";

			var result = SwarmingGate.Evaluate(Query(Agent(1, "DMA1")), Query(Agent(1, "DMA1"), Agent(3, "DMA3"), stale));

			Assert.AreEqual(SwarmingStatus.Disabled, result.Status);
			Assert.IsTrue(result.AllowsSyncCheck);
			Assert.IsNull(result.OperatorMessage);
			Assert.AreEqual("All connected DataMiner Agents report that Swarming is disabled.", result.Reason);
			Assert.IsTrue(result.Notes.Single().Contains("Disconnected"));
		}

		[TestMethod]
		public void Evaluate_LocalOnlyAgentDisabled_UsesSameReason()
		{
			var result = SwarmingGate.Evaluate(Query(Agent(1, "DMA1")), Query(Agent(1, "DMA1")));

			Assert.AreEqual(SwarmingStatus.Disabled, result.Status);
			Assert.AreEqual("All connected DataMiner Agents report that Swarming is disabled.", result.Reason);
		}

		[TestMethod]
		public void Evaluate_LocalRequestFailed_ReturnsUnknown()
		{
			AssertUnknown(SwarmingGate.Evaluate(new InfoQueryResult { Error = "TimeoutException: x" }, Query(Agent(1, "DMA1"))), "LocalDataMinerInfo request failed");
		}

		[TestMethod]
		public void Evaluate_LocalRowMissing_ReturnsUnknown()
		{
			AssertUnknown(SwarmingGate.Evaluate(Query(), Query(Agent(1, "DMA1"))), "no rows");
			AssertUnknown(SwarmingGate.Evaluate(new InfoQueryResult(), Query(Agent(1, "DMA1"))), "no rows");
		}

		[TestMethod]
		public void Evaluate_LocalRowNotTyped_ReturnsUnknown()
		{
			AssertUnknown(SwarmingGate.Evaluate(Query(AgentInfo.FromMessage(null)), Query(Agent(1, "DMA1"))), "did not return local agent info");
		}

		[TestMethod]
		public void Evaluate_MultipleLocalRows_ReturnsUnknown()
		{
			AssertUnknown(SwarmingGate.Evaluate(Query(Agent(1, "DMA1"), Agent(2, "DMA2")), Query(Agent(1, "DMA1"))), "exactly 1");
		}

		[TestMethod]
		public void Evaluate_ConnectedAgentReportsEnabled_ReturnsUnknown()
		{
			AssertUnknown(SwarmingGate.Evaluate(Query(Agent(1, "DMA1")), Query(Agent(1, "DMA1"), Agent(2, "DMA2", swarming: true))), "DMA 2");
		}

		[TestMethod]
		public void Evaluate_ClusterUnavailableOrEmpty_ReturnsUnknown()
		{
			AssertUnknown(SwarmingGate.Evaluate(Query(Agent(1, "DMA1")), new InfoQueryResult { Error = "x" }), "DataMinerInfo request failed");
			AssertUnknown(SwarmingGate.Evaluate(Query(Agent(1, "DMA1")), Query()), "no rows");
			AssertUnknown(SwarmingGate.Evaluate(Query(Agent(1, "DMA1")), Query(Agent(1, "DMA1"), AgentInfo.FromMessage(null))), "not DataMiner Agent info");
		}

		[TestMethod]
		public void Evaluate_LocalAgentNotConnectedInCluster_ReturnsUnknown()
		{
			AssertUnknown(SwarmingGate.Evaluate(Query(Agent(1, "DMA1")), Query(Agent(2, "DMA2"))), "not listed as a connected agent");
		}

		[TestMethod]
		public void Evaluate_DefaultResponseMessages_AreNotAcceptedAsDisabled()
		{
			var placeholder = new GetDataMinerInfoResponseMessage();
			Assert.AreEqual(DataMinerAgentConnectionState.Normal, placeholder.ConnectionState, "Precondition: a default message looks connected.");

			var result = SwarmingGate.Evaluate(Query(AgentInfo.FromMessage(placeholder)), Query(AgentInfo.FromMessage(new GetDataMinerInfoResponseMessage())));

			AssertUnknown(result, "not a valid DataMiner ID");
		}

		[TestMethod]
		public void Evaluate_DisconnectedLocalRowWithNormalClusterRow_ReturnsUnknown()
		{
			var local = Agent(1, "DMA1");
			local.IsConnectionNormal = false;
			local.ConnectionState = "Disconnected";

			AssertUnknown(SwarmingGate.Evaluate(Query(local), Query(Agent(1, "DMA1"))), "ConnectionState is Disconnected");
		}

		[TestMethod]
		public void Evaluate_SameIdConnectedRowWithDifferentIdentity_ReturnsUnknown()
		{
			AssertUnknown(SwarmingGate.Evaluate(Query(Agent(1, "DMA1")), Query(Agent(1, "OTHERHOST"))), "different identity");
			AssertUnknown(SwarmingGate.Evaluate(Query(Agent(1, "DMA1")), Query(Agent(1, "DMA1", ip: "10.0.0.99"))), "different identity");

			var otherGuid = Agent(1, "DMA1");
			otherGuid.DataMinerGuid = Guid.NewGuid();
			AssertUnknown(SwarmingGate.Evaluate(Query(Agent(1, "DMA1")), Query(otherGuid)), "different identity");
		}

		[TestMethod]
		public void Evaluate_UnidentifiedLocalRowReportingEnabled_IsUnknownNotEnabled()
		{
			var local = Agent(0, "DMA0", swarming: true);

			AssertUnknown(SwarmingGate.Evaluate(Query(local), Query(Agent(1, "DMA1"))), "not a valid DataMiner ID");
		}

		[TestMethod]
		public void Evaluate_MalformedConnectedRow_IsUnknownButMissingFailoverHostsDoNotBlock()
		{
			var local = Agent(1, "HOST1");
			var malformed = new AgentInfo { IsTyped = true, IsConnectionNormal = true, ConnectionState = "Normal" };
			var disconnected = Agent(0, "10.0.0.7", ip: "10.0.0.7");
			disconnected.IsConnectionNormal = false;
			disconnected.ConnectionState = "OtherCluster";

			AssertUnknown(SwarmingGate.Evaluate(Query(local), Query(Agent(1, "HOST1"), malformed)), "does not identify a DataMiner Agent");
			Assert.AreEqual(SwarmingStatus.Disabled, SwarmingGate.Evaluate(Query(local), Query(Agent(1, "HOST1"), disconnected)).Status);

			var failoverLocal = Agent(2, "MAINHOST", ip: "10.0.0.100");
			failoverLocal.IsFailover = true;
			failoverLocal.FailoverRawIPs = new string[0];
			var failoverRow = Agent(2, "MAINHOST", ip: "10.0.0.100");
			failoverRow.IsFailover = true;
			failoverRow.FailoverRawIPs = new string[0];
			Assert.AreEqual(SwarmingStatus.Disabled, SwarmingGate.Evaluate(Query(failoverLocal), Query(failoverRow)).Status, "Missing physical Failover addresses only affect the regional preflight.");
		}

		[TestMethod]
		public void Query_SendThrows_ReturnsErrorInsteadOfRows()
		{
			DMSMessage[] raw;
			var result = InfoQueryResult.Query(() => { throw new InvalidOperationException("no SLNet"); }, out raw);

			Assert.IsNull(result.Rows);
			Assert.AreEqual("InvalidOperationException: no SLNet", result.Error);
			AssertUnknown(SwarmingGate.Evaluate(result, Query(Agent(1, "DMA1"))), "no SLNet");
		}

		[TestMethod]
		public void FromMessage_TypedRow_CopiesSwarmingAndTopology()
		{
			var guid = Guid.NewGuid();
			var message = new GetDataMinerInfoResponseMessage
			{
				ID = 7,
				ComputerName = "HOST7",
				PrimaryIP = "10.0.0.7",
				IsSwarmingEnabled = true,
				IsFailover = true,
				DataMinerGuid = guid,
				FailoverRawIPs = new[] { "10.0.0.8", "10.0.0.9" },
				FailoverIsBackup = true,
				FailoverPartnerName = "HOST8",
			};

			var info = AgentInfo.FromMessage(message);

			Assert.IsTrue(info.IsTyped);
			Assert.AreEqual(7, info.Id);
			Assert.IsTrue(info.IsSwarmingEnabled);
			Assert.IsTrue(info.IsFailover);
			Assert.AreEqual(guid, info.DataMinerGuid);
			Assert.IsTrue(info.FailoverIsBackup);
			Assert.AreEqual("HOST8", info.FailoverPartnerName);
			Assert.AreEqual(message.ConnectionState == DataMinerAgentConnectionState.Normal, info.IsConnectionNormal);
		}

		internal static AgentInfo Agent(int id, string name, bool swarming = false, string ip = null, string[] failoverIps = null, bool isBackup = false, string partner = null)
		{
			return new AgentInfo
			{
				IsTyped = true,
				Id = id,
				ComputerName = name,
				PrimaryIP = ip ?? "10.0.0." + id,
				IsFailover = failoverIps != null && failoverIps.Length > 0,
				FailoverRawIPs = failoverIps,
				FailoverIsBackup = isBackup,
				FailoverPartnerName = partner,
				IsSwarmingEnabled = swarming,
				IsConnectionNormal = true,
				ConnectionState = "Normal",
			};
		}

		internal static InfoQueryResult Query(params AgentInfo[] rows)
		{
			return new InfoQueryResult { Rows = rows.ToList() };
		}

		private static void AssertUnknown(SwarmingGateResult result, string reasonFragment)
		{
			Assert.AreEqual(SwarmingStatus.Unknown, result.Status);
			Assert.IsFalse(result.AllowsSyncCheck);
			Assert.AreEqual(SwarmingGate.UnknownMessage, result.OperatorMessage);
			Assert.AreNotEqual(SwarmingGate.EnabledMessage, result.OperatorMessage);
			StringAssert.Contains(result.Reason, reasonFragment);
		}
	}

	[TestClass]
	public class RegionalTopologyTests
	{
		[TestMethod]
		public void Build_StandaloneAndFailoverPair_UsesPrimaryIpAndPhysicalFailoverIps()
		{
			var standalone = SwarmingGateTests.Agent(1, "SA", ip: "10.0.0.1");
			var pair = SwarmingGateTests.Agent(2, "MAINHOST", ip: "10.0.0.100", failoverIps: new[] { "10.0.0.2", "10.0.0.3" }, partner: "BACKUPHOST");

			var topology = RegionalTopologyBuilder.Build(new[] { standalone, pair });

			Assert.AreEqual(0, topology.Issues.Count);
			CollectionAssert.AreEqual(new[] { "10.0.0.1", "10.0.0.2", "10.0.0.3" }, topology.Targets.Select(t => t.Address).ToArray());
			Assert.AreEqual(FailoverRole.Standalone, topology.Targets[0].Role);
			Assert.AreEqual("MAINHOST", topology.Targets[1].ComputerName);
			Assert.AreEqual(FailoverRole.Backup, topology.Targets[2].Role);
			Assert.AreEqual("BACKUPHOST", topology.Targets[2].ComputerName);
			Assert.IsFalse(topology.Targets.Any(t => t.Address == "10.0.0.100"), "The Failover virtual IP must not be used.");
		}

		[TestMethod]
		public void Build_RowReportedByBackup_NormalizesNames()
		{
			var pair = SwarmingGateTests.Agent(2, "BACKUPHOST", failoverIps: new[] { "10.0.0.2", "10.0.0.3" }, isBackup: true, partner: "MAINHOST");

			var topology = RegionalTopologyBuilder.Build(new[] { pair });

			Assert.AreEqual("MAINHOST", topology.Targets.Single(t => t.Role == FailoverRole.Main).ComputerName);
			Assert.AreEqual("10.0.0.2", topology.Targets.Single(t => t.Role == FailoverRole.Main).Address);
			Assert.AreEqual("BACKUPHOST", topology.Targets.Single(t => t.Role == FailoverRole.Backup).ComputerName);
		}

		[TestMethod]
		public void Build_SameDmaIdOnDifferentHosts_KeepsBothHosts()
		{
			var topology = RegionalTopologyBuilder.Build(new[] { SwarmingGateTests.Agent(5, "A", ip: "10.0.0.5"), SwarmingGateTests.Agent(5, "B", ip: "10.0.0.6") });

			Assert.AreEqual(2, topology.Targets.Count);
		}

		[TestMethod]
		public void Build_ConflictingAndDuplicateAddresses_ReadOnceAndFlagConflict()
		{
			var rows = new[]
			{
				SwarmingGateTests.Agent(1, "A", ip: "10.0.0.1"),
				SwarmingGateTests.Agent(1, "A", ip: "10.0.0.1"),
				SwarmingGateTests.Agent(9, "Z", ip: " 10.0.0.1 "),
			};

			var topology = RegionalTopologyBuilder.Build(rows);

			Assert.AreEqual(1, topology.Targets.Count);
			Assert.AreEqual(1, topology.Targets[0].AlsoReportedAs.Count);
			Assert.AreEqual(1, topology.Issues.Count);
			StringAssert.Contains(topology.Issues[0], "attribution is ambiguous");
			Assert.IsTrue(topology.Notes.Any(n => n.StartsWith("Duplicate row", StringComparison.Ordinal)));
		}

		[TestMethod]
		public void Build_AmbiguousAddress_IsNeverReadAndNeverReportedOk()
		{
			var rows = new[]
			{
				SwarmingGateTests.Agent(1, "A", ip: "2001:db8:0:0:0:0:0:1"),
				SwarmingGateTests.Agent(9, "Z", ip: "2001:DB8::1"),
				SwarmingGateTests.Agent(2, "B", ip: "10.0.0.2"),
			};
			var topology = RegionalTopologyBuilder.Build(rows);
			var notes = new List<string>();
			var routed = LocalIdentityResolver.Route(topology.Targets, rows[2], new[] { "10.0.0.2" }, "B", notes);
			var opened = new List<string>();

			var observations = RegionalSettingsCollector.ReadAll(
				routed,
				() => new RegionalSettingsTests.FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "1252").With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC"),
				t =>
				{
					opened.Add(t.Target.Address);
					return new RegionalSettingsTests.FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "1252").With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC");
				},
				() => TimeSpan.Zero,
				TimeSpan.FromMinutes(10));
			var lines = RegionalReport.Format(topology, observations, notes);

			Assert.AreEqual(2, topology.Targets.Count, "IPv6 spellings of one address must be recognized as the same address.");
			Assert.IsTrue(topology.Targets.Single(t => t.Address == "2001:db8::1").AddressAmbiguous);
			Assert.AreEqual(1, topology.UncoveredHosts.Count);
			Assert.AreEqual(ReadRoute.Skipped, routed.Single(r => r.Target.Address == "2001:db8::1").Route);
			Assert.AreEqual(0, opened.Count, "Credentials must not be sent to an ambiguous address.");
			Assert.IsFalse(lines.Any(l => l.StartsWith("OK:", StringComparison.Ordinal)), String.Join(Environment.NewLine, lines));
		}

		[TestMethod]
		public void Build_MalformedRows_AreFlaggedNotCovered()
		{
			var rows = new[]
			{
				AgentInfo.FromMessage(null),
				SwarmingGateTests.Agent(2, "NOIP", ip: " "),
				SwarmingGateTests.Agent(3, "THREE", failoverIps: new[] { "a", "b", "c" }),
				SwarmingGateTests.Agent(4, "EMPTYBACKUP", failoverIps: new[] { "10.0.0.4", string.Empty }),
			};

			var topology = RegionalTopologyBuilder.Build(rows);

			Assert.AreEqual(4, topology.Issues.Count);
			Assert.AreEqual(0, topology.Targets.Count, "No address from an unresolved row may be probed.");
			Assert.AreEqual(6, topology.UncoveredHosts.Count);
			Assert.AreEqual(1, RegionalTopologyBuilder.Build(new AgentInfo[0]).Issues.Count);
		}

		[TestMethod]
		public void Build_FailoverPairWithoutPhysicalAddresses_IsNotCoveredAndNeverFallsBackToVip()
		{
			var pair = SwarmingGateTests.Agent(2, "MAINHOST", ip: "10.0.0.100", partner: "BACKUPHOST");
			pair.IsFailover = true;
			pair.FailoverRawIPs = new string[0];

			var topology = RegionalTopologyBuilder.Build(new[] { pair });

			Assert.AreEqual(0, topology.Targets.Count);
			Assert.AreEqual(2, topology.UncoveredHosts.Count);
			StringAssert.Contains(topology.Issues.Single(), "IsFailover is true");

			var lines = RegionalReport.Format(topology, new RegionalObservation[0], new List<string>());
			Assert.IsFalse(lines.Any(l => l.StartsWith("OK:", StringComparison.Ordinal)), string.Join("\n", lines));
			Assert.IsTrue(lines.Any(l => l.StartsWith("TOPOLOGY WARNING: not covered:", StringComparison.Ordinal)));
		}

		[TestMethod]
		public void Build_PlaceholderRows_AreNeverProbed()
		{
			var otherCluster = SwarmingGateTests.Agent(3, "10.0.0.3", ip: "10.0.0.3");
			otherCluster.IsConnectionNormal = false;
			otherCluster.ConnectionState = "OtherCluster";
			var unknownId = SwarmingGateTests.Agent(0, "10.0.0.4", ip: "10.0.0.4");
			var badAddress = SwarmingGateTests.Agent(5, "HOST5", ip: "not an address!");

			var topology = RegionalTopologyBuilder.Build(new[] { otherCluster, unknownId, badAddress, SwarmingGateTests.Agent(1, "HOST1") });

			CollectionAssert.AreEqual(new[] { "10.0.0.1" }, topology.Targets.Select(t => t.Address).ToArray());
			Assert.AreEqual(3, topology.UncoveredHosts.Count);
		}

		[TestMethod]
		public void Build_ValidPair_ProbesBackupAndOnlyTrustsReportingHostName()
		{
			var pair = SwarmingGateTests.Agent(2, "MAINHOST", ip: "10.0.0.100", failoverIps: new[] { "10.0.0.2", "10.0.0.3" }, partner: "Partner Agent");

			var topology = RegionalTopologyBuilder.Build(new[] { pair });

			Assert.IsTrue(topology.Targets.Single(t => t.Role == FailoverRole.Main).ComputerNameVerified);
			var backup = topology.Targets.Single(t => t.Role == FailoverRole.Backup);
			Assert.AreEqual("10.0.0.3", backup.Address);
			Assert.IsFalse(backup.ComputerNameVerified);
			Assert.AreEqual(0, topology.UncoveredHosts.Count);
		}

		[TestMethod]
		public void Build_ConflictingClaimsOnOneAddress_AreNeverRoutedOrReportedOk()
		{
			var otherGuid = SwarmingGateTests.Agent(1, "A", ip: "10.0.0.1");
			otherGuid.DataMinerGuid = Guid.NewGuid();
			var malformedPair = SwarmingGateTests.Agent(7, "M", failoverIps: new[] { "10.0.0.7", string.Empty });
			var cases = new[]
			{
				new { Name = "different DataMiner GUID", Rows = new[] { SwarmingGateTests.Agent(1, "A", ip: "10.0.0.1"), otherGuid }, Address = "10.0.0.1", Spellings = new[] { "10.0.0.1" }, Opened = new string[0] },
				new { Name = "different spelling of one IPv4 address", Rows = new[] { SwarmingGateTests.Agent(5, "E", ip: "10.0.0.5"), SwarmingGateTests.Agent(6, "F", ip: "010.0.0.5") }, Address = "10.0.0.5", Spellings = new[] { "10.0.0.5", "010.0.0.5" }, Opened = new string[0] },
				new { Name = "Failover group address claimed by a standalone agent", Rows = new[] { SwarmingGateTests.Agent(2, "MAINHOST", ip: "10.0.0.100", failoverIps: new[] { "10.0.0.2", "10.0.0.3" }, partner: "BACKUPHOST"), SwarmingGateTests.Agent(9, "Z", ip: "10.0.0.100") }, Address = "10.0.0.100", Spellings = new[] { "10.0.0.100" }, Opened = new[] { "10.0.0.2", "10.0.0.3" } },
				new { Name = "physical address of a malformed Failover row", Rows = new[] { malformedPair, SwarmingGateTests.Agent(8, "H", ip: "10.0.0.7") }, Address = "10.0.0.7", Spellings = new[] { "10.0.0.7" }, Opened = new string[0] },
				new { Name = "host name with different case and terminal dot", Rows = new[] { SwarmingGateTests.Agent(3, "C", ip: "Host3.corp."), SwarmingGateTests.Agent(4, "D", ip: "host3.CORP") }, Address = "host3.corp", Spellings = new[] { "Host3.corp.", "host3.CORP", "host3.corp" }, Opened = new string[0] },
			};

			foreach (var c in cases)
			{
				var topology = RegionalTopologyBuilder.Build(c.Rows);
				var routed = LocalIdentityResolver.Route(topology.Targets, null, new string[0], "EXECUTIONHOST", new List<string>());
				routed.ForEach(r => r.UserName = "u");
				var opened = new List<string>();
				var observations = RegionalSettingsCollector.ReadAll(
					routed,
					() =>
					{
						opened.Add("(local)");
						return new RegionalSettingsTests.FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "1252").With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC");
					},
					t =>
					{
						opened.Add(t.Target.Address);
						return new RegionalSettingsTests.FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "1252").With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC");
					},
					() => TimeSpan.Zero,
					TimeSpan.FromMinutes(10));
				var lines = RegionalReport.Format(topology, observations, new List<string>());

				CollectionAssert.AreEqual(c.Opened, opened, c.Name + ": opened " + String.Join(", ", opened));
				Assert.IsFalse(opened.Any(a => c.Spellings.Contains(a, StringComparer.OrdinalIgnoreCase)), c.Name + ": the conflicting address must never be opened.");
				Assert.IsFalse(routed.Any(r => r.Target.Address == c.Address && r.Route != ReadRoute.Skipped), c.Name);
				Assert.IsTrue(topology.UncoveredHosts.Count > 0 || topology.Targets.Any(t => t.AddressAmbiguous), c.Name);
				Assert.IsFalse(lines.Any(l => l.StartsWith("OK:", StringComparison.Ordinal)), c.Name + ": " + String.Join(Environment.NewLine, lines));
			}
		}

		[TestMethod]
		public void Build_HostnameModePairAndCorroboratingRows_AreStillRead()
		{
			var pair = SwarmingGateTests.Agent(2, "MAINHOST", ip: "10.0.0.2", failoverIps: new[] { "10.0.0.2", "10.0.0.3" }, partner: "BACKUPHOST");
			var reportedByBackup = SwarmingGateTests.Agent(2, "BACKUPHOST", ip: "10.0.0.2", failoverIps: new[] { "10.0.0.2", "10.0.0.3" }, isBackup: true, partner: "MAINHOST");

			var topology = RegionalTopologyBuilder.Build(new[] { pair, reportedByBackup });

			Assert.AreEqual(0, topology.Issues.Count, String.Join("; ", topology.Issues));
			CollectionAssert.AreEqual(new[] { "10.0.0.2", "10.0.0.3" }, topology.Targets.Select(t => t.Address).ToArray());
			Assert.IsTrue(topology.Targets.All(t => t.ComputerNameVerified && !t.AddressAmbiguous));
			Assert.AreEqual("BACKUPHOST", topology.Targets[1].ComputerName);
		}

		[TestMethod]
		public void Build_UnverifiedClaimBetweenDifferentVerifiedNames_IsAmbiguousInEveryRowOrder()
		{
			string[] pair = { "10.0.0.2", "10.0.0.3" };
			var mainOrientation = new[]
			{
				SwarmingGateTests.Agent(2, "B1", ip: "10.0.0.100", failoverIps: pair, isBackup: true, partner: "MAINALIAS"),
				SwarmingGateTests.Agent(2, "M1", ip: "10.0.0.100", failoverIps: pair, partner: "B1"),
				SwarmingGateTests.Agent(2, "M2", ip: "10.0.0.100", failoverIps: pair, partner: "B1"),
			};
			var backupOrientation = new[]
			{
				SwarmingGateTests.Agent(2, "M1", ip: "10.0.0.100", failoverIps: pair, partner: "BACKUPALIAS"),
				SwarmingGateTests.Agent(2, "B1", ip: "10.0.0.100", failoverIps: pair, isBackup: true, partner: "M1"),
				SwarmingGateTests.Agent(2, "B2", ip: "10.0.0.100", failoverIps: pair, isBackup: true, partner: "M1"),
			};
			var cases = new[]
			{
				new { Name = "Main", Rows = mainOrientation, Conflicting = "10.0.0.2", Consistent = "10.0.0.3", ConsistentName = "B1" },
				new { Name = "Backup", Rows = backupOrientation, Conflicting = "10.0.0.3", Consistent = "10.0.0.2", ConsistentName = "M1" },
			};

			foreach (var c in cases)
			{
				foreach (int[] order in new[] { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } })
				{
					string name = c.Name + " " + String.Join(",", order);
					var topology = RegionalTopologyBuilder.Build(order.Select(i => c.Rows[i]).ToArray());
					var routed = LocalIdentityResolver.Route(topology.Targets, null, new string[0], "EXECUTIONHOST", new List<string>());
					routed.ForEach(r => r.UserName = "u");
					var opened = new List<string>();
					var observations = RegionalSettingsCollector.ReadAll(
						routed,
						() => { throw new InvalidOperationException(); },
						t =>
						{
							opened.Add(t.Target.Address);
							return new RegionalSettingsTests.FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "1252").With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC");
						},
						() => TimeSpan.Zero,
						TimeSpan.FromMinutes(10));
					var lines = RegionalReport.Format(topology, observations, new List<string>());

					Assert.IsFalse(routed.Any(r => r.Target.Address == c.Conflicting && r.Route != ReadRoute.Skipped), name);
					CollectionAssert.AreEqual(new[] { c.Consistent }, opened, name);
					var consistent = topology.Targets.Single(t => t.Address == c.Consistent);
					Assert.IsTrue(consistent.ComputerNameVerified && !consistent.AddressAmbiguous, name);
					Assert.AreEqual(c.ConsistentName, consistent.ComputerName, name);
					Assert.IsTrue(topology.Issues.Any(i => i.StartsWith("Address " + c.Conflicting + " is reported for both", StringComparison.Ordinal)), name);
					Assert.IsFalse(lines.Any(l => l.StartsWith("OK:", StringComparison.Ordinal)), name + ": " + String.Join(Environment.NewLine, lines));
				}
			}
		}

		[TestMethod]
		public void Build_NonUnicastOrLocalNameAddresses_AreNeverReadButStillCollide()
		{
			var loopback = SwarmingGateTests.Agent(1, "LOOP", ip: "127.0.0.1");
			var rows = new[]
			{
				loopback,
				SwarmingGateTests.Agent(9, "Z", ip: "127.0.0.1"),
				SwarmingGateTests.Agent(3, "MC", ip: "224.0.0.5"),
				SwarmingGateTests.Agent(4, "LH", ip: "LocalHost."),
				SwarmingGateTests.Agent(5, "BC", ip: "255.255.255.255"),
				SwarmingGateTests.Agent(6, "V6", ip: "::1"),
				SwarmingGateTests.Agent(7, "MAPPED", ip: "::ffff:127.0.0.2"),
				SwarmingGateTests.Agent(8, "ANY", ip: "0.0.0.0"),
				SwarmingGateTests.Agent(11, "SUB", ip: "db.localhost"),
				SwarmingGateTests.Agent(2, "OK", ip: "10.0.0.2"),
				SwarmingGateTests.Agent(10, "FOMAIN", ip: "10.0.0.110", failoverIps: new[] { "10.0.0.10", "ff02::1" }, partner: "FOBACKUP"),
			};

			var topology = RegionalTopologyBuilder.Build(rows);
			var routed = LocalIdentityResolver.Route(topology.Targets, null, new string[0], "EXECUTIONHOST", new List<string>());
			routed.ForEach(r => r.UserName = "u");
			var opened = new List<string>();
			var observations = RegionalSettingsCollector.ReadAll(
				routed,
				() => { throw new InvalidOperationException(); },
				t =>
				{
					opened.Add(t.Target.Address);
					return new RegionalSettingsTests.FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "1252").With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC");
				},
				() => TimeSpan.Zero,
				TimeSpan.FromMinutes(10));
			var lines = RegionalReport.Format(topology, observations, new List<string>());

			Assert.IsNull(AgentIdentity.GetIdentityProblem(loopback), "Regional read eligibility must not change the Swarming identity check.");
			CollectionAssert.AreEqual(new[] { "10.0.0.2", "10.0.0.10" }, opened);
			CollectionAssert.AreEqual(new[] { "10.0.0.2", "10.0.0.10" }, topology.Targets.Select(t => t.Address).ToArray());
			Assert.AreEqual(10, topology.UncoveredHosts.Count, String.Join("; ", topology.UncoveredHosts));
			Assert.IsTrue(topology.Issues.Any(i => i.StartsWith("Address 127.0.0.1 is reported for both", StringComparison.Ordinal)), "Collisions on a rejected address must still be reported.");
			Assert.AreEqual(9, topology.Issues.Count(i => i.Contains("so it is not read (no connection or credentials are sent to it)")), String.Join("; ", topology.Issues));
			Assert.IsFalse(lines.Any(l => l.StartsWith("OK:", StringComparison.Ordinal)), String.Join(Environment.NewLine, lines));

			foreach (string address in new[] { "10.0.0.1", "1.0.0.0", "223.255.255.255", "2001:db8::1", "host.example", "localhost.example" })
			{
				Assert.IsNull(RegionalTopologyBuilder.GetEndpointProblem(address), address);
			}
		}

		[TestMethod]
		public void Build_ScopedIPv6LoopbackOrUnspecified_IsNeverReadButScopedUnicastIs()
		{
			var rows = new[]
			{
				SwarmingGateTests.Agent(1, "LOOP", ip: "::1%3"),
				SwarmingGateTests.Agent(2, "ANY", ip: "::%3"),
				SwarmingGateTests.Agent(3, "LINK", ip: "fe80::1%3"),
				SwarmingGateTests.Agent(4, "GLOBAL", ip: "2001:db8::4"),
			};

			var topology = RegionalTopologyBuilder.Build(rows);
			var routed = LocalIdentityResolver.Route(topology.Targets, null, new string[0], "EXECUTIONHOST", new List<string>());
			routed.ForEach(r => r.UserName = "u");
			var opened = new List<string>();
			var observations = RegionalSettingsCollector.ReadAll(
				routed,
				() => { throw new InvalidOperationException(); },
				t =>
				{
					opened.Add(t.Target.Address);
					return new RegionalSettingsTests.FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "1252").With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC");
				},
				() => TimeSpan.Zero,
				TimeSpan.FromMinutes(10));
			var lines = RegionalReport.Format(topology, observations, new List<string>());

			CollectionAssert.AreEqual(new[] { "fe80::1%3", "2001:db8::4" }, opened);
			Assert.AreEqual(2, topology.UncoveredHosts.Count, String.Join("; ", topology.UncoveredHosts));
			Assert.AreEqual(2, topology.Issues.Count(i => i.Contains("so it is not read (no connection or credentials are sent to it)")), String.Join("; ", topology.Issues));
			Assert.IsFalse(lines.Any(l => l.StartsWith("OK:", StringComparison.Ordinal)), String.Join(Environment.NewLine, lines));

			foreach (string address in new[] { "::1%3", "::%3", "::1%1", "0:0:0:0:0:0:0:1%12" })
			{
				Assert.IsNotNull(RegionalTopologyBuilder.GetEndpointProblem(address), address);
			}

			foreach (string address in new[] { "fe80::1%3", "2001:db8::1%3", "::2" })
			{
				Assert.IsNull(RegionalTopologyBuilder.GetEndpointProblem(address), address);
			}
		}

		[TestMethod]
		public void Build_GroupAddressWithAmbiguousIPv4Form_IsNotExemptAndCollidesWithEveryHostItCouldName()
		{
			var pair = SwarmingGateTests.Agent(2, "MAINHOST", ip: "192.168.010.5", failoverIps: new[] { "192.168.10.5", "192.168.10.6" }, partner: "BACKUPHOST");
			var standalone = SwarmingGateTests.Agent(8, "S8", ip: "192.168.8.5");

			foreach (var rows in new[] { new[] { pair, standalone }, new[] { standalone, pair } })
			{
				string name = rows[0].ComputerName;
				var topology = RegionalTopologyBuilder.Build(rows);
				var routed = LocalIdentityResolver.Route(topology.Targets, null, new string[0], "EXECUTIONHOST", new List<string>());
				routed.ForEach(r => r.UserName = "u");
				var opened = new List<string>();
				var observations = RegionalSettingsCollector.ReadAll(
					routed,
					() => { throw new InvalidOperationException(); },
					t =>
					{
						opened.Add(t.Target.Address);
						return new RegionalSettingsTests.FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "1252").With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC");
					},
					() => TimeSpan.Zero,
					TimeSpan.FromMinutes(10));
				var lines = RegionalReport.Format(topology, observations, new List<string>());

				CollectionAssert.AreEqual(new[] { "192.168.10.6" }, opened, name);
				Assert.IsFalse(topology.Targets.Single(t => t.Address == "192.168.10.6").ComputerNameVerified, name + ": the partner name stays unverified.");
				foreach (string address in new[] { "192.168.10.5", "192.168.8.5" })
				{
					Assert.IsTrue(topology.Targets.Single(t => t.Address == address).AddressAmbiguous, name + " " + address);
					Assert.AreEqual(ReadRoute.Skipped, routed.Single(r => r.Target.Address == address).Route, name + " " + address);
					Assert.IsTrue(topology.Issues.Any(i => i.StartsWith("Address " + address + " is reported for both", StringComparison.Ordinal)), name + " " + address);
				}

				Assert.IsFalse(lines.Any(l => l.StartsWith("OK:", StringComparison.Ordinal)), name + ": " + String.Join(Environment.NewLine, lines));
			}
		}

		[TestMethod]
		public void Build_RepeatedConflictingHost_IsCountedOnceInEveryRowOrder()
		{
			var rows = new[]
			{
				SwarmingGateTests.Agent(1, "A", ip: "10.0.0.1"),
				SwarmingGateTests.Agent(1, "A", ip: "10.0.0.1"),
				SwarmingGateTests.Agent(9, "Z", ip: "10.0.0.1"),
			};

			foreach (int[] order in new[] { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } })
			{
				string name = String.Join(",", order);
				var topology = RegionalTopologyBuilder.Build(order.Select(i => rows[i]).ToArray());
				var routed = LocalIdentityResolver.Route(topology.Targets, null, new string[0], "EXECUTIONHOST", new List<string>());
				routed.ForEach(r => r.UserName = "u");
				var opened = new List<string>();
				var observations = RegionalSettingsCollector.ReadAll(
					routed,
					() =>
					{
						opened.Add("(local)");
						return new RegionalSettingsTests.FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "1252").With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC");
					},
					t =>
					{
						opened.Add(t.Target.Address);
						return new RegionalSettingsTests.FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "1252").With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC");
					},
					() => TimeSpan.Zero,
					TimeSpan.FromMinutes(10));
				var lines = RegionalReport.Format(topology, observations, new List<string>());

				Assert.AreEqual(0, opened.Count, name + ": nothing may be opened, but opened " + String.Join(", ", opened));
				var target = topology.Targets.Single();
				Assert.IsTrue(target.AddressAmbiguous, name);
				Assert.AreEqual(1, target.AlsoReportedAs.Count, name);
				Assert.AreEqual(1, topology.UncoveredHosts.Count, name + ": " + String.Join("; ", topology.UncoveredHosts));
				Assert.AreEqual(1, topology.Issues.Count, name + ": " + String.Join("; ", topology.Issues));
				Assert.AreEqual(1, topology.Notes.Count(n => n.StartsWith("Duplicate row", StringComparison.Ordinal)), name);
				Assert.IsFalse(lines.Any(l => l.StartsWith("OK:", StringComparison.Ordinal)), name + ": " + String.Join(Environment.NewLine, lines));
			}
		}
	}

	[TestClass]
	public class LocalIdentityResolverTests
	{
		[TestMethod]
		public void Route_FullMatchOnMain_ReadsMainLocallyAndBackupRemotely()
		{
			var local = SwarmingGateTests.Agent(2, "MAINHOST", failoverIps: new[] { "10.0.0.2", "10.0.0.3" }, partner: "BACKUPHOST");
			var topology = RegionalTopologyBuilder.Build(new[] { local });
			var notes = new List<string>();

			var routed = LocalIdentityResolver.Route(topology.Targets, local, new[] { "10.0.0.2", "10.0.0.100" }, "mainhost", notes);

			Assert.AreEqual(ReadRoute.Local, routed[0].Route);
			Assert.AreEqual(ReadRoute.Remote, routed[1].Route);
			Assert.AreEqual(0, notes.Count);
		}

		[TestMethod]
		public void Route_ActiveBackupExecutesScript_ReadsBackupLocally()
		{
			var local = SwarmingGateTests.Agent(2, "BACKUPHOST", failoverIps: new[] { "10.0.0.2", "10.0.0.3" }, isBackup: true, partner: "MAINHOST");
			var topology = RegionalTopologyBuilder.Build(new[] { local });

			var routed = LocalIdentityResolver.Route(topology.Targets, local, new[] { "10.0.0.3" }, "BACKUPHOST.corp.local", new List<string>());

			Assert.AreEqual(ReadRoute.Remote, routed.Single(r => r.Target.Role == FailoverRole.Main).Route);
			Assert.AreEqual(ReadRoute.Local, routed.Single(r => r.Target.Role == FailoverRole.Backup).Route);
		}

		[TestMethod]
		public void Route_PartialMatch_IsSkippedNotMisattributed()
		{
			var local = SwarmingGateTests.Agent(1, "HOST1", ip: "10.0.0.1");
			var other = SwarmingGateTests.Agent(2, "HOST2", ip: "10.0.0.2");
			var topology = RegionalTopologyBuilder.Build(new[] { local, other });
			var notes = new List<string>();

			var routed = LocalIdentityResolver.Route(topology.Targets, local, new[] { "10.0.0.1" }, "SOMEOTHERNAME", notes);

			Assert.AreEqual(ReadRoute.Skipped, routed[0].Route);
			StringAssert.Contains(routed[0].Reason, "computer name differs");
			Assert.AreEqual(ReadRoute.Remote, routed[1].Route);
			StringAssert.Contains(notes.Single(), "was not identified");
		}

		[TestMethod]
		public void Route_UnverifiedPartnerNameLikeExecutionHost_IsStillReadRemotely()
		{
			var local = SwarmingGateTests.Agent(2, "HOST1", failoverIps: new[] { "10.0.0.2", "10.0.0.3" }, partner: "host1");
			var topology = RegionalTopologyBuilder.Build(new[] { local });

			var routed = LocalIdentityResolver.Route(topology.Targets, local, new[] { "10.0.0.2", "10.0.0.100" }, "HOST1", new List<string>());

			Assert.AreEqual(ReadRoute.Local, routed.Single(r => r.Target.Role == FailoverRole.Main).Route);
			Assert.AreEqual(ReadRoute.Remote, routed.Single(r => r.Target.Role == FailoverRole.Backup).Route);

			routed = LocalIdentityResolver.Route(topology.Targets, local, new[] { "10.0.0.3" }, "SOMEOTHERNAME", new List<string>());
			StringAssert.Contains(routed.Single(r => r.Target.Role == FailoverRole.Backup).Reason, "computer name unverified");
		}
	}

	[TestClass]
	public class RegionalSettingsTests
	{
		[TestMethod]
		public void Parsers_RegistryFormats_AreParsedInvariant()
		{
			int value;
			Assert.IsTrue(RegionalSettingsReader.TryParseLcid("0409", out value));
			Assert.AreEqual(0x0409, value);
			Assert.IsTrue(RegionalSettingsReader.TryParseLcid("00000813", out value));
			Assert.AreEqual(0x0813, value);
			Assert.IsFalse(RegionalSettingsReader.TryParseLcid("0x0409", out value));
			Assert.IsFalse(RegionalSettingsReader.TryParseLcid("0000", out value));
			Assert.IsFalse(RegionalSettingsReader.TryParseLcid(string.Empty, out value));

			Assert.IsTrue(RegionalSettingsReader.TryParseCodePage("65001", out value));
			Assert.AreEqual(65001, value);
			Assert.IsTrue(RegionalSettingsReader.TryParseCodePage("1252", out value));
			Assert.IsFalse(RegionalSettingsReader.TryParseCodePage("-1", out value));
			Assert.IsFalse(RegionalSettingsReader.TryParseCodePage("1,252", out value));
			Assert.IsFalse(RegionalSettingsReader.TryParseCodePage("70000", out value));

			Assert.AreEqual("W. Europe Standard Time", RegionalSettingsReader.ParseTimeZoneId("W. Europe Standard Time\0garbage"));
			Assert.IsNull(RegionalSettingsReader.ParseTimeZoneId("  "));
		}

		[TestMethod]
		public void Read_OneFieldUnavailable_OtherFieldsStillReported()
		{
			var reader = new FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "65001");

			var observation = RegionalSettingsReader.Read(Target("10.0.0.1"), "test", reader);

			Assert.AreEqual(0x0409, observation.Lcid);
			Assert.AreEqual("en-US", observation.LocaleName);
			Assert.AreEqual(65001, observation.Acp);
			Assert.IsNull(observation.TimeZoneId);
			Assert.AreEqual("registry value not found", observation.TimeZoneError);
		}

		[TestMethod]
		public void Read_BadValueOrReaderException_ReportsFieldError()
		{
			var reader = new FakeRegistry()
				.With(RegionalSettingsReader.LanguageKey, "Default", "en-US")
				.Throwing(RegionalSettingsReader.CodePageKey, "ACP", new UnauthorizedAccessException("Access is denied."))
				.With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC");

			var observation = RegionalSettingsReader.Read(Target("10.0.0.1"), "test", reader);

			StringAssert.Contains(observation.LocaleError, "hexadecimal LCID expected");
			Assert.AreEqual("UnauthorizedAccessException: Access is denied.", observation.AcpError);
			Assert.AreEqual("UTC", observation.TimeZoneId);
		}

		[TestMethod]
		public void Compare_IdenticalValues_ReportsOkWithoutWarnings()
		{
			var lines = RegionalComparison.Compare(new[] { Obs("10.0.0.1", 0x409, 1252, "GMT Standard Time"), Obs("10.0.0.2", 0x409, 1252, "gmt standard time") });

			Assert.IsTrue(lines.All(l => l.StartsWith("OK:", StringComparison.Ordinal)), string.Join("\n", lines));
		}

		[TestMethod]
		public void Compare_DifferentValues_WarnsPerField()
		{
			var lines = RegionalComparison.Compare(new[] { Obs("10.0.0.1", 0x409, 1252, "GMT Standard Time"), Obs("10.0.0.2", 0x813, 65001, "Romance Standard Time") });

			Assert.IsTrue(lines.Contains("WARNING: System locale differs between hosts:"));
			Assert.IsTrue(lines.Contains("WARNING: ANSI code page differs between hosts:"));
			Assert.IsTrue(lines.Contains("WARNING: Time zone ID differs between hosts:"));
			Assert.IsTrue(lines.Any(l => l.Contains("65001: STANDALONE")));
		}

		[TestMethod]
		public void Compare_UnavailableHost_IsNeverReportedAsMatch()
		{
			var down = new RegionalObservation { Target = Target("10.0.0.3"), HostError = "connection failed" };

			var lines = RegionalComparison.Compare(new[] { Obs("10.0.0.1", 0x409, 1252, "UTC"), Obs("10.0.0.2", 0x409, 1252, "UTC"), down });

			Assert.AreEqual(3, lines.Count);
			Assert.IsTrue(lines.All(l => l.StartsWith("WARNING:", StringComparison.Ordinal) && l.Contains("not verified on 1 host(s)") && l.Contains("10.0.0.3")));
		}

		[TestMethod]
		public void Compare_SingleOrNoReadableHost_DoesNotClaimMatch()
		{
			var single = RegionalComparison.Compare(new[] { Obs("10.0.0.1", 0x409, 1252, "UTC") });
			var none = RegionalComparison.Compare(new[] { new RegionalObservation { Target = Target("10.0.0.1"), HostError = "x" } });

			Assert.IsTrue(single.All(l => l.Contains("single host in scope")));
			Assert.IsTrue(none.All(l => l.StartsWith("WARNING:", StringComparison.Ordinal) && l.Contains("not available on any host")));
		}

		[TestMethod]
		public void ReadAll_RoutesFailuresAndBudgetPerHost()
		{
			var routed = new List<RoutedTarget>
			{
				new RoutedTarget { Target = Target("10.0.0.1"), Route = ReadRoute.Local },
				new RoutedTarget { Target = Target("10.0.0.2"), Route = ReadRoute.Remote, UserName = "CORP\\alice" },
				new RoutedTarget { Target = Target("10.0.0.3"), Route = ReadRoute.Skipped, Reason = "not read: partial" },
				new RoutedTarget { Target = Target("10.0.0.4"), Route = ReadRoute.Remote, UserName = "CORP\\alice" },
			};
			int remoteOpens = 0;
			var elapsed = new Queue<TimeSpan>(new[] { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromHours(1) });

			var observations = RegionalSettingsCollector.ReadAll(
				routed,
				() => new FakeRegistry().With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC"),
				t =>
				{
					remoteOpens++;
					throw new System.Runtime.InteropServices.COMException("The RPC server is unavailable.");
				},
				() => elapsed.Dequeue(),
				TimeSpan.FromMinutes(10));

			Assert.AreEqual(4, observations.Count);
			Assert.AreEqual("UTC", observations[0].TimeZoneId);
			StringAssert.Contains(observations[1].HostError, "RPC server is unavailable");
			Assert.AreEqual("not read: partial", observations[2].HostError);
			StringAssert.Contains(observations[3].HostError, "time budget");
			Assert.AreEqual(1, remoteOpens);
			CollectionAssert.AreEqual(new[] { false, false, true, false }, observations.Select(o => o.Skipped).ToArray());
		}

		[TestMethod]
		public void Format_ReportLabelsConfiguredValuesAndCountsWarnings()
		{
			var topology = RegionalTopologyBuilder.Build(new[] { SwarmingGateTests.Agent(1, "A", ip: "10.0.0.1"), SwarmingGateTests.Agent(2, "B", ip: "10.0.0.2") });
			var observations = new[] { Obs("10.0.0.1", 0x409, 1252, "UTC"), Obs("10.0.0.2", 0x409, 65001, "UTC") };

			var lines = RegionalReport.Format(topology, observations, new List<string>());

			Assert.AreEqual("Regional settings: 1 warning(s). Warnings do not stop the sync check and nothing is changed on any host.", lines[0]);
			Assert.AreEqual("These are configured values; a pending reboot can leave live settings different.", lines[1]);
			Assert.IsTrue(lines.Contains("    ANSI code page: 65001 (UTF-8)"));
			Assert.IsFalse(lines.Any(l => l.Contains("HKLM") || l.Contains("CurrentControlSet")), String.Join(Environment.NewLine, lines));
		}

		[TestMethod]
		public void Format_FailedHostsKeepTheirWarningsWithoutRegistryPaths()
		{
			var topology = RegionalTopologyBuilder.Build(new[] { SwarmingGateTests.Agent(1, "A", ip: "10.0.0.1"), SwarmingGateTests.Agent(2, "B", ip: "10.0.0.2"), SwarmingGateTests.Agent(3, "C", ip: "10.0.0.3") });
			var timedOut = new RegionalObservation { Target = Target("10.0.0.2"), Method = "test", HostError = "not read: the WMI helper did not finish within 60 seconds and was stopped, so its output was not used." };
			var budget = new RegionalObservation { Target = Target("10.0.0.3"), Method = "test", HostError = "not read: the preflight time budget of 10 minutes was used up." };

			var lines = RegionalReport.Format(topology, new[] { Obs("10.0.0.1", 0x409, 1252, "UTC"), timedOut, budget }, new List<string>());

			Assert.AreEqual("These are configured values; a pending reboot can leave live settings different.", lines[1]);
			Assert.IsTrue(lines.Contains("    Time zone ID: UTC"));
			Assert.IsTrue(lines.Contains("[STANDALONE DMA 1 'H10.0.0.1' => 10.0.0.1] read via test"), String.Join(Environment.NewLine, lines));
			Assert.IsTrue(lines.Contains("[STANDALONE DMA 1 'H10.0.0.2' => 10.0.0.2] not read via test"), String.Join(Environment.NewLine, lines));
			Assert.IsTrue(lines.Contains("[STANDALONE DMA 1 'H10.0.0.3' => 10.0.0.3] not read via test"), String.Join(Environment.NewLine, lines));
			Assert.IsTrue(lines.Contains("    WARNING: " + timedOut.HostError));
			Assert.IsTrue(lines.Contains("    WARNING: " + budget.HostError));
			Assert.IsFalse(lines.Any(l => l.Contains("HKLM") || l.Contains("CurrentControlSet")), String.Join(Environment.NewLine, lines));
		}

		[TestMethod]
		public void Format_SkippedHostWithoutReasonOrMethod_StaysExplicit()
		{
			var topology = RegionalTopologyBuilder.Build(new[] { SwarmingGateTests.Agent(1, "A", ip: "10.0.0.1") });
			var skipped = new RegionalObservation { Target = Target("10.0.0.1"), Skipped = true };
			var unknown = new RegionalObservation { Target = Target("10.0.0.2"), HostError = "read failed: X" };

			var lines = RegionalReport.Format(topology, new[] { skipped, unknown }, new List<string>());

			Assert.IsTrue(lines.Contains("[STANDALONE DMA 1 'H10.0.0.1' => 10.0.0.1]"), String.Join(Environment.NewLine, lines));
			Assert.IsTrue(lines.Contains("    WARNING: Regional settings not checked. No reason was recorded."), String.Join(Environment.NewLine, lines));
			Assert.IsTrue(lines.Contains("[STANDALONE DMA 1 'H10.0.0.2' => 10.0.0.2] not read via an unknown method"), String.Join(Environment.NewLine, lines));
		}

		[TestMethod]
		public void ReadAll_ReaderAndDisposeFailures_AreWarningsNotAborts()
		{
			var routed = new List<RoutedTarget>
			{
				new RoutedTarget { Target = Target("10.0.0.1"), Route = ReadRoute.Local },
				new RoutedTarget { Target = Target("10.0.0.2"), Route = ReadRoute.Remote, UserName = "CORP\\alice" },
			};

			var observations = RegionalSettingsCollector.ReadAll(
				routed,
				() => new FakeRegistry { DisposeError = new InvalidOperationException("dispose broke") }.With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC"),
				t => new FakeRegistry { DisposeError = new InvalidOperationException("dispose broke") },
				() => TimeSpan.Zero,
				TimeSpan.FromMinutes(10));

			Assert.AreEqual("UTC", observations[0].TimeZoneId);
			StringAssert.Contains(observations[0].CleanupError, "dispose broke");
			StringAssert.Contains(observations[1].CleanupError, "dispose broke");

			var lines = RegionalReport.Format(RegionalTopologyBuilder.Build(new[] { SwarmingGateTests.Agent(1, "A", ip: "10.0.0.1") }), observations, new List<string>());
			Assert.IsTrue(lines.Contains("    WARNING: closing the connection failed: InvalidOperationException: dispose broke"));
		}

		[TestMethod]
		public void Credentials_MissingOrUnverifiableAuthority_IsSkippedBeforeAnyRemoteOpen()
		{
			var standalone = RegionalTopologyBuilder.Build(new[] { SwarmingGateTests.Agent(1, "HOST1", ip: "10.0.0.1") }).Targets.Single();
			var partner = RegionalTopologyBuilder.Build(new[] { SwarmingGateTests.Agent(2, "MAINHOST", failoverIps: new[] { "10.0.0.2", "10.0.0.3" }, partner: "BACKUPHOST") })
				.Targets.Single(t => t.Role == FailoverRole.Backup);

			foreach (string user in new[] { string.Empty, " ", null })
			{
				var routed = new List<RoutedTarget> { new RoutedTarget { Target = standalone, Route = ReadRoute.Remote } };
				WmiCredentialFormatter.AssignCredentials(routed, string.Empty, user);
				Assert.AreEqual(ReadRoute.Skipped, routed[0].Route);
				Assert.IsNull(routed[0].UserName);
				StringAssert.Contains(routed[0].Reason, "process identity");

				int opens = 0;
				RegionalSettingsCollector.ReadAll(routed, () => null, t => { opens++; return null; }, () => TimeSpan.Zero, TimeSpan.FromMinutes(10));
				Assert.AreEqual(0, opens);
			}

			var partnerRoute = new List<RoutedTarget> { new RoutedTarget { Target = partner, Route = ReadRoute.Remote } };
			WmiCredentialFormatter.AssignCredentials(partnerRoute, string.Empty, "alice");
			Assert.AreEqual(ReadRoute.Skipped, partnerRoute[0].Route);
			StringAssert.Contains(partnerRoute[0].Reason, "Use DOMAIN\\user or user@domain");

			int remoteWithoutUser = 0;
			var unassigned = new List<RoutedTarget> { new RoutedTarget { Target = standalone, Route = ReadRoute.Remote } };
			var observations = RegionalSettingsCollector.ReadAll(unassigned, () => null, t => { remoteWithoutUser++; return null; }, () => TimeSpan.Zero, TimeSpan.FromMinutes(10));
			Assert.AreEqual(0, remoteWithoutUser);
			StringAssert.Contains(observations[0].HostError, "no validated user name");
		}

		[TestMethod]
		public void LocalAccountForUnverifiedBackup_IsSkippedBeforeAnyOpenAndReportedOnce()
		{
			var local = SwarmingGateTests.Agent(2, "MAINHOST", failoverIps: new[] { "10.0.0.2", "10.0.0.3" }, partner: "BACKUPHOST");
			var topology = RegionalTopologyBuilder.Build(new[] { local });
			var notes = new List<string>();
			var routed = LocalIdentityResolver.Route(topology.Targets, local, new[] { "10.0.0.2", "10.0.0.100" }, "MAINHOST", notes);
			WmiCredentialFormatter.AssignCredentials(routed, string.Empty, "alice");
			var remoteOpens = new List<string>();

			var observations = RegionalSettingsCollector.ReadAll(
				routed,
				() => new FakeRegistry().With(RegionalSettingsReader.LanguageKey, "Default", "0409").With(RegionalSettingsReader.CodePageKey, "ACP", "1252").With(RegionalSettingsReader.TimeZoneKey, "TimeZoneKeyName", "UTC"),
				t =>
				{
					remoteOpens.Add(t.Target.Address);
					return new FakeRegistry();
				},
				() => TimeSpan.Zero,
				TimeSpan.FromMinutes(10));
			var lines = RegionalReport.Format(topology, observations, notes);
			string report = String.Join(Environment.NewLine, lines);

			Assert.AreEqual(0, remoteOpens.Count, "No connection is opened to a host that is skipped.");
			Assert.IsTrue(observations.Single(o => o.Target.Role == FailoverRole.Backup).Skipped);
			int header = lines.IndexOf("[BACKUP DMA 2 'BACKUPHOST' => 10.0.0.3]");
			Assert.IsTrue(header > 0, report);
			Assert.AreEqual("    WARNING: Regional settings not checked. SyncCheck could not verify the backup's Windows computer name for the local account. Use DOMAIN\\user or user@domain.", lines[header + 1], report);
			Assert.IsFalse(lines[header + 2].StartsWith("    ", StringComparison.Ordinal), report);
			Assert.AreEqual(1, lines.Count(l => l.Contains("Regional settings not checked")), report);
			Assert.IsFalse(report.Contains("not read: SyncCheck") || report.Contains("read via not read"), report);
			Assert.IsTrue(lines.Contains("[MAIN DMA 2 'MAINHOST' => 10.0.0.2] read via local registry"), report);
			Assert.AreEqual(3, lines.Count(l => l.StartsWith("WARNING: ", StringComparison.Ordinal) && l.EndsWith("not verified on 1 host(s): BACKUP 'BACKUPHOST' => 10.0.0.3.", StringComparison.Ordinal)), report);
			Assert.AreEqual("Regional settings: 4 warning(s). Warnings do not stop the sync check and nothing is changed on any host.", lines[0], report);
		}

		[TestMethod]
		public void Credentials_DomainUpnAndVerifiedLocalForms_ArePreservedOrRejected()
		{
			var verified = new RegionalTarget { Address = "10.0.0.1", ComputerName = "HOST1", ComputerNameVerified = true };
			var unverified = new RegionalTarget { Address = "10.0.0.2", ComputerName = "HOST2", ComputerNameVerified = false };
			var fqdn = new RegionalTarget { Address = "10.0.0.3", ComputerName = "HOST3.corp.local", ComputerNameVerified = true };

			Assert.AreEqual("CORP\\alice", BuildName("CORP", "alice", unverified));
			Assert.AreEqual("alice@corp.example.com", BuildName(string.Empty, "alice@corp.example.com", unverified));
			Assert.AreEqual("HOST1\\alice", BuildName(string.Empty, "alice", verified));
			Assert.IsNull(BuildName(string.Empty, "alice", unverified));
			Assert.IsNull(BuildName(string.Empty, "alice", fqdn), "A friendly or DNS name is never used as the local account authority.");
			Assert.IsNull(BuildName("CORP", "alice@corp.example.com", verified), "DOMAIN plus UPN is ambiguous.");
			Assert.IsNull(BuildName(string.Empty, "@corp", verified));
			Assert.IsNull(BuildName(string.Empty, "a\\b", verified));
			Assert.IsNull(BuildName("CO/RP", "alice", verified));
		}

		private static string BuildName(string domain, string user, RegionalTarget target)
		{
			string userName;
			string reason;
			bool ok = WmiCredentialFormatter.TryBuildUserName(domain, user, target, out userName, out reason);
			Assert.AreEqual(ok, reason == null, reason);
			return userName;
		}

		[TestMethod]
		public void Compare_UncoveredHosts_NeverReportsOk()
		{
			var lines = RegionalComparison.Compare(new[] { Obs("10.0.0.1", 0x409, 1252, "UTC"), Obs("10.0.0.2", 0x409, 1252, "UTC") }, 1);

			Assert.AreEqual(3, lines.Count);
			Assert.IsTrue(lines.All(l => l.StartsWith("WARNING:", StringComparison.Ordinal) && l.Contains("1 expected host(s) not covered")), string.Join("\n", lines));
		}

		private static RegionalTarget Target(string address)
		{
			return new RegionalTarget { Address = address, Role = FailoverRole.Standalone, DmaId = 1, ComputerName = "H" + address };
		}

		private static RegionalObservation Obs(string address, int lcid, int acp, string zone)
		{
			return new RegionalObservation { Target = Target(address), Method = "test", Lcid = lcid, Acp = acp, TimeZoneId = zone };
		}

		internal sealed class FakeRegistry : IRegistryStringReader
		{
			private readonly Dictionary<string, Func<string>> values = new Dictionary<string, Func<string>>();

			public FakeRegistry With(string key, string name, string value)
			{
				values[key + "|" + name] = () => value;
				return this;
			}

			public FakeRegistry Throwing(string key, string name, Exception ex)
			{
				values[key + "|" + name] = () => { throw ex; };
				return this;
			}

			public string ReadString(string subKey, string valueName)
			{
				Func<string> read;
				if (!values.TryGetValue(subKey + "|" + valueName, out read))
				{
					throw new RegistryReadException("registry value not found");
				}

				return read();
			}

			public void Dispose()
			{
				if (DisposeError != null)
				{
					throw DisposeError;
				}
			}

			public Exception DisposeError { get; set; }
		}
	}

	[TestClass]
	public class ScriptDataReportTests
	{
		[TestMethod]
		public void SkippedReport_DoesNotLookLikeASyncPass()
		{
			var data = new ScriptData(null);
			data.SyncCheckStatus = ScriptData.StatusSkippedSwarming;
			data.AddError("SYNC CHECK NOT PERFORMED: " + SwarmingGate.EnabledMessage);

			string text = data.GetPreflightText() + data.GetErrorText();

			StringAssert.Contains(text, "Sync Check status: SKIPPED");
			Assert.IsFalse(text.Contains("No ERRORS"));
		}

		[TestMethod]
		public void InterruptedReport_HasErrorReasonAndIncompleteStatus()
		{
			var data = new ScriptData(null);
			data.SyncCheckStatus = ScriptData.StatusInterrupted;
			data.AddError("SYNC CHECK INTERRUPTED: InvalidOperationException: boom The results are incomplete.");

			string text = data.GetPreflightText() + data.GetErrorText();

			StringAssert.Contains(text, "Sync Check status: INTERRUPTED");
			StringAssert.Contains(text, "SYNC CHECK INTERRUPTED: InvalidOperationException: boom");
			Assert.IsFalse(text.Contains("No ERRORS"));
			Assert.AreNotEqual(SwarmingGate.EnabledMessage, Script.InterruptedMessage);
		}

		[TestMethod]
		public void FinishReport_WriteFailure_FailsTheRunWithoutReplacingAKnownReason()
		{
			var log = new List<string>();
			Func<string> failingWrite = () => { throw new System.IO.IOException("disk full"); };

			string completed = Script.FinishReport(failingWrite, null, ScriptData.StatusCompleted, log.Add, out string completedPath);
			string gated = Script.FinishReport(failingWrite, SwarmingGate.EnabledMessage, ScriptData.StatusSkippedSwarming, log.Add, out string gatedPath);
			string written = Script.FinishReport(() => "report.txt", null, ScriptData.StatusCompleted, log.Add, out string writtenPath);

			Assert.AreEqual(Script.ReportNotWrittenMessage, completed);
			Assert.IsFalse(completed.Contains("disk full"));
			Assert.AreEqual(SwarmingGate.EnabledMessage, gated);
			Assert.IsNull(written);
			Assert.IsNull(completedPath);
			Assert.IsNull(gatedPath);
			Assert.AreEqual("report.txt", writtenPath);
			Assert.AreEqual(2, log.Count);
			StringAssert.Contains(log[0], "IOException");
		}

		[TestMethod]
		public void FinishReportThenReportCompletion_CompletedReportWithFindingsSaved_AttemptsOneEventWithTheSavedPath()
		{
			const string SavedPath = @"C:\Skyline_Data\SyncCheckResults\SyncCheckResult_20261231_1139.txt";
			var calls = new List<string>();
			var data = new ScriptData(null) { SyncCheckStatus = ScriptData.StatusCompleted };
			data.AddError("Duplicate element found");

			string reason = Script.FinishReport(() => { calls.Add("write"); return SavedPath; }, null, data.SyncCheckStatus, calls.Add, out string savedReportPath);
			bool attempted = Script.ReportCompletion(reason, data.SyncCheckStatus, savedReportPath, message => calls.Add("event: " + message), calls.Add);

			Assert.IsTrue(attempted);
			CollectionAssert.AreEqual(new[] { "write", "event: Sync Check finished. Review the report for findings: " + SavedPath }, calls);
		}

		[TestMethod]
		public void ReportCompletion_NotCompletedFailedOrNotSaved_GeneratesNoEvent()
		{
			Action<string> noEvent = message => Assert.Fail("No completion event expected: " + message);
			var log = new List<string>();
			string notWritten = Script.FinishReport(() => { throw new System.IO.IOException("disk full"); }, null, ScriptData.StatusCompleted, log.Add, out string notWrittenPath);

			Assert.IsFalse(Script.ReportCompletion(SwarmingGate.EnabledMessage, ScriptData.StatusSkippedSwarming, "report.txt", noEvent, log.Add));
			Assert.IsFalse(Script.ReportCompletion(SwarmingGate.UnknownMessage, ScriptData.StatusNotStartedSwarmingUnknown, "report.txt", noEvent, log.Add));
			Assert.IsFalse(Script.ReportCompletion(null, ScriptData.StatusAborted, "report.txt", noEvent, log.Add));
			Assert.IsFalse(Script.ReportCompletion(Script.InterruptedMessage, ScriptData.StatusInterrupted, "report.txt", noEvent, log.Add));
			Assert.IsFalse(Script.ReportCompletion(null, ScriptData.StatusRunning, "report.txt", noEvent, log.Add));
			Assert.IsFalse(Script.ReportCompletion(notWritten, ScriptData.StatusCompleted, notWrittenPath, noEvent, log.Add));
			Assert.IsFalse(Script.ReportCompletion(null, ScriptData.StatusCompleted, null, noEvent, log.Add));
			Assert.AreEqual(1, log.Count);
		}

		[TestMethod]
		public void ReportCompletion_EventFailure_IsLoggedOnceWithoutRetryOrWriteFailure()
		{
			var log = new List<string>();
			int attempts = 0;
			Action<string> failingEvent = message =>
			{
				attempts++;
				throw new Skyline.DataMiner.Net.Exceptions.DataMinerException("secret-detail");
			};

			bool attempted = Script.ReportCompletion(null, ScriptData.StatusCompleted, "report.txt", failingEvent, log.Add);

			Assert.IsTrue(attempted);
			Assert.AreEqual(1, attempts);
			Assert.AreEqual(1, log.Count);
			StringAssert.Contains(log[0], "completion information event");
			StringAssert.Contains(log[0], "DataMinerException");
			Assert.IsFalse(log[0].Contains("secret-detail"));
			Assert.IsFalse(log[0].Contains(Script.ReportNotWrittenMessage));
			Assert.ThrowsException<Skyline.DataMiner.Automation.ScriptAbortException>(() => Script.ReportCompletion(null, ScriptData.StatusCompleted, "report.txt", message => { throw new Skyline.DataMiner.Automation.ScriptAbortException("abort"); }, log.Add));
			Assert.AreEqual(1, log.Count);
		}

		[TestMethod]
		public void FolderRetrievalFailure_InterruptsTheRunWithAStableReason()
		{
			var data = new ScriptData(null);
			data.SyncCheckStatus = ScriptData.StatusRunning;
			var failure = new System.ComponentModel.Win32Exception(1326, "logon failure for secret-user");

			FolderRetrievalException wrapped = FolderRetrievalException.FromFailure(data, 7, failure);
			string reason = Script.MarkInterrupted(data, wrapped);
			string text = data.GetPreflightText() + data.GetErrorText();

			Assert.AreSame(failure, wrapped.InnerException);
			Assert.IsFalse(wrapped.Message.Contains("secret-user"));
			Assert.AreEqual(Script.InterruptedMessage, reason);
			Assert.AreEqual(ScriptData.StatusInterrupted, data.SyncCheckStatus);
			StringAssert.Contains(text, "Sync Check status: INTERRUPTED");
			StringAssert.Contains(text, "SYNC CHECK INTERRUPTED: The folder information of DMA 7 could not be retrieved or compared (Win32Exception). The results are incomplete.");
			StringAssert.Contains(text, "RetrieveInfoFromFolders Exception -> Win32Exception");
			Assert.IsFalse(text.Contains("No ERRORS"));
			Assert.AreEqual(Script.InterruptedMessage, Script.FinishReport(() => "report.txt", reason, data.SyncCheckStatus, s => { }, out string savedReportPath));
			Assert.IsFalse(Script.ReportCompletion(reason, data.SyncCheckStatus, savedReportPath, s => Assert.Fail("No completion event expected."), s => { }));
		}

		[TestMethod]
		public void RecordSwarmingGate_Enabled_OmitsDetailFromPreflightButKeepsErrorsEntry()
		{
			var gate = SwarmingGate.Evaluate(SwarmingGateTests.Query(SwarmingGateTests.Agent(1, "DMA1", swarming: true)), SwarmingGateTests.Query(SwarmingGateTests.Agent(1, "DMA1", swarming: true)));
			var data = new ScriptData(null);

			SyncCheckPreflight.RecordSwarmingGate(data, gate);
			string preflight = data.GetPreflightText();
			string errors = data.GetErrorText();

			StringAssert.Contains(preflight, "Swarming status: ENABLED (source: " + gate.Source + ")");
			Assert.IsFalse(preflight.Contains("Swarming detail:"));
			Assert.IsFalse(preflight.Contains(gate.Reason));
			StringAssert.Contains(preflight, "Sync Check status: " + ScriptData.StatusSkippedSwarming);
			StringAssert.Contains(preflight, SwarmingGate.EnabledMessage);
			Assert.AreEqual("SYNC CHECK NOT PERFORMED: Sync Check is not intended for use on DataMiner Systems with Swarming enabled. The local DataMiner Agent reports Swarming enabled.", data.lErrors.Single());
			StringAssert.Contains(errors, data.lErrors.Single());
		}

		[TestMethod]
		public void RecordSwarmingGate_DisabledOrUnknown_KeepsDetailInPreflight()
		{
			var disabled = SwarmingGate.Evaluate(SwarmingGateTests.Query(SwarmingGateTests.Agent(1, "DMA1")), SwarmingGateTests.Query(SwarmingGateTests.Agent(1, "DMA1")));
			var unknown = SwarmingGate.Evaluate(SwarmingGateTests.Query(SwarmingGateTests.Agent(1, "DMA1")), new InfoQueryResult { Error = "x" });
			var disabledData = new ScriptData(null);
			var unknownData = new ScriptData(null);

			SyncCheckPreflight.RecordSwarmingGate(disabledData, disabled);
			SyncCheckPreflight.RecordSwarmingGate(unknownData, unknown);

			StringAssert.Contains(disabledData.GetPreflightText(), "Swarming detail: " + disabled.Reason);
			Assert.AreEqual(0, disabledData.lErrors.Count);
			StringAssert.Contains(unknownData.GetPreflightText(), "Swarming detail: " + unknown.Reason);
			StringAssert.Contains(unknownData.GetPreflightText(), "Sync Check status: " + ScriptData.StatusNotStartedSwarmingUnknown);
			Assert.AreEqual("SYNC CHECK NOT PERFORMED: " + SwarmingGate.UnknownMessage + " " + unknown.Reason, unknownData.lErrors.Single());
		}

		[TestMethod]
		public void PreflightText_StartsWithStartTimeAndExecutingLoginBeforeVersion()
		{
			var data = new ScriptData(null);
			data.StartedAt = new DateTimeOffset(2026, 12, 31, 10, 51, 57, new TimeSpan(5, 45, 0));
			data.ExecutedBy = Script.ReadExecutedBy(() => " CORP\\operator ", s => { });
			data.SyncCheckStatus = ScriptData.StatusSkippedSwarming;

			string[] lines = data.GetPreflightText().Split(new[] { Environment.NewLine }, StringSplitOptions.None);

			Assert.AreEqual("####PREFLIGHT", lines[1]);
			Assert.AreEqual("Started at (server time): 2026-12-31T10:51:57", lines[3]);
			Assert.AreEqual("Executed by: CORP\\operator", lines[4]);
			Assert.AreEqual("Sync Check version: " + Script.ScriptVersion, lines[5]);
			Assert.AreEqual("Sync Check status: " + ScriptData.StatusSkippedSwarming, lines[6]);
		}

		[TestMethod]
		public void ExecutedBy_MissingOrUnreadableLogin_IsUnavailableWithoutFallbackOrLeak()
		{
			var log = new List<string>();
			string empty = Script.ReadExecutedBy(() => null, log.Add);
			string blank = Script.ReadExecutedBy(() => "  ", log.Add);
			string failed = Script.ReadExecutedBy(() => { throw new InvalidOperationException("secret-password"); }, log.Add);
			var data = new ScriptData(null) { ExecutedBy = failed };

			string text = data.GetPreflightText();

			Assert.IsNull(empty);
			Assert.IsNull(blank);
			Assert.IsNull(failed);
			StringAssert.Contains(text, "Started at (server time): Unavailable");
			StringAssert.Contains(text, "Executed by: Unavailable" + Environment.NewLine);
			Assert.AreEqual(1, log.Count);
			StringAssert.Contains(log[0], "InvalidOperationException");
			Assert.IsFalse(log[0].Contains("secret-password"));
			Assert.ThrowsException<Skyline.DataMiner.Automation.ScriptAbortException>(() => Script.ReadExecutedBy(() => { throw new Skyline.DataMiner.Automation.ScriptAbortException("abort"); }, log.Add));
		}

		[TestMethod]
		public void DebugLogging_ClusterRetrievalLineHasInvariantLocalTimestampAndNoVersion()
		{
			System.Threading.Thread thread = System.Threading.Thread.CurrentThread;
			CultureInfo originalCulture = thread.CurrentCulture;
			try
			{
				// Thai Buddhist calendar plus a non-colon time separator: any culture-sensitive formatting would change the year and the separators.
				var culture = new CultureInfo("th-TH");
				culture.DateTimeFormat.TimeSeparator = ".";
				thread.CurrentCulture = culture;
				var data = new ScriptData(null);

				new DMSHelper2(data, new DMSMessage[0], string.Empty, string.Empty, string.Empty);

				const string Prefix = "Start Retrieving Cluster DMA's (server time): ";
				string line = data.lDebug.Single();
				StringAssert.StartsWith(line, Prefix);
				string stamp = line.Substring(Prefix.Length);
				StringAssert.Matches(stamp, new System.Text.RegularExpressions.Regex("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}$"));
				DateTime timestamp;
				Assert.IsTrue(DateTime.TryParseExact(stamp, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp), line);
				Assert.IsFalse(data.GetDebugText().Contains("Sync Check v"));
			}
			finally
			{
				thread.CurrentCulture = originalCulture;
			}
		}
	}

	/// <summary>
	/// Runs the real folder readers of DMAFolderHelper on local fixture folders in a test-owned directory below the test output folder.
	/// The readers are private, so they are reached through reflection instead of widening the script's surface. No share, network or DataMiner is used.
	/// </summary>
	[TestClass]
	public class FolderXmlReadTests
	{
		private const string SyncFileName = "{DO_NOT_REMOVE_C0E05277-A7C5-4969-904D-E2E52076400A}.xml";

		private static readonly Type FolderHelperType = typeof(DMSHelper2).GetNestedType("DMAFolderHelper", BindingFlags.NonPublic);

		private string fixtureRoot;

		[TestInitialize]
		public void CreateFixtureRoot()
		{
			fixtureRoot = Path.Combine(Path.GetDirectoryName(typeof(FolderXmlReadTests).Assembly.Location), "SyncCheckFolderFixtures", Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(fixtureRoot);
		}

		[TestCleanup]
		public void RemoveFixtureRoot()
		{
			if (Directory.Exists(fixtureRoot))
			{
				Directory.Delete(fixtureRoot, true);
			}

			string parent = Path.GetDirectoryName(fixtureRoot);
			if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
			{
				Directory.Delete(parent);
			}
		}

		[TestMethod]
		public void LockedOrUnreadableXml_IsNotAParseFinding_AndInterruptsTheRun()
		{
			string main = Path.Combine(fixtureRoot, "main");
			string backup = Path.Combine(fixtureRoot, "backup");
			WriteElement(backup, "Readable", 1);
			WriteService(Path.Combine(main, "Services"), "Readable", 1);
			var cases = new[]
			{
				new { Method = "GetElementsBackup", File = WriteElement(backup, "Locked", 2), Kind = "ElementDetails" },
				new { Method = "GetServicesMain", File = WriteService(Path.Combine(main, "Services"), "Locked", 2), Kind = "ServiceDetails" },
				new { Method = "GetRemoteServicesBackup", File = WriteService(Path.Combine(backup, "RemoteServices", "9"), "Locked", 3), Kind = "ServiceDetails" },
				new { Method = "GetSyncFilesMain", File = WriteSync(main), Kind = "SyncInfo" },
			};

			foreach (var c in cases)
			{
				var data = new ScriptData(null);
				data.SyncCheckStatus = ScriptData.StatusRunning;
				Exception failure;
				using (new FileStream(c.File, FileMode.Open, FileAccess.Read, FileShare.None))
				{
					failure = Invoke(NewHelper(main, backup), c.Method, data);
				}

				Assert.IsNotNull(failure, c.Method + ": a locked file must not be reported as a parse finding.");
				Assert.AreEqual(typeof(IOException), failure.GetType(), c.Method);
				AssertUnreadableReported(data, failure, c.Kind, c.File);
			}

			// An actual read failure that is not a sharing violation: Element.xml is a directory, so opening it is denied.
			string notAFile = Path.Combine(main, "Elements", "NotAFile", "Element.xml");
			Directory.CreateDirectory(notAFile);
			var denied = new ScriptData(null);
			denied.SyncCheckStatus = ScriptData.StatusRunning;
			Exception deniedFailure = Invoke(NewHelper(main, backup), "GetElementsMain", denied);

			Assert.IsInstanceOfType(deniedFailure, typeof(UnauthorizedAccessException));
			AssertUnreadableReported(denied, deniedFailure, "ElementDetails", notAFile);
		}

		[TestMethod]
		public void MalformedMissingAndReadableXml_AreStillReportedAsFindings()
		{
			string main = Path.Combine(fixtureRoot, "main");
			string backup = Path.Combine(fixtureRoot, "backup");
			foreach (string side in new[] { main, backup })
			{
				string[] names = { "BadData", "Broken", "Missing", "Readable" };
				for (int i = 0; i < names.Length; i++)
				{
					WriteElement(side, names[i], i + 1);
				}

				WriteService(Path.Combine(side, "Services"), "Svc", 1);
			}

			File.WriteAllText(Path.Combine(main, "Elements", "Broken", "Element.xml"), "<Element dataMinerId=\"7\"");
			File.WriteAllText(Path.Combine(main, "Elements", "BadData", "Element.xml"), "<Element dataMinerId=\"7\" id=\"x\" />");
			File.Delete(Path.Combine(main, "Elements", "Missing", "Element.xml"));
			File.WriteAllText(Path.Combine(main, "Services", "Svc", "Service.xml"), "not xml");
			Directory.CreateDirectory(Path.Combine(main, "Files", "SyncInfo"));
			File.WriteAllText(WriteSync(backup), "<Changes>");

			var data = new ScriptData(null);
			object helper = NewHelper(main, backup);
			foreach (string method in new[] { "GetElementsMain", "GetElementsBackup", "GetServicesMain", "GetServicesBackup", "GetSyncFilesMain", "GetSyncFilesBackup" })
			{
				Assert.IsNull(Invoke(helper, method, data), method);
			}

			AssertFinding(data, "ElementDetails", Path.Combine(main, "Elements", "Broken", "Element.xml"), "XmlException");
			AssertFinding(data, "ElementDetails", Path.Combine(main, "Elements", "BadData", "Element.xml"), "FormatException");
			AssertFinding(data, "ElementDetails", Path.Combine(main, "Elements", "Missing", "Element.xml"), "FileNotFoundException");
			AssertFinding(data, "ServiceDetails", Path.Combine(main, "Services", "Svc", "Service.xml"), "XmlException");
			AssertFinding(data, "SyncInfo", Path.Combine(main, "Files", "SyncInfo", SyncFileName), "FileNotFoundException");
			AssertFinding(data, "SyncInfo", Path.Combine(backup, "Files", "SyncInfo", SyncFileName), "XmlException");
			Assert.AreEqual(6, data.lErrors.Count, String.Join(Environment.NewLine, data.lErrors));

			IDictionary elementsMain = (IDictionary)FolderHelperType.GetProperty("ElementsMain").GetValue(helper);
			Assert.IsNotNull(elementsMain["Readable"]);
			Assert.IsNull(elementsMain["Broken"]);
			Assert.IsNull(elementsMain["BadData"]);
			Assert.IsNull(elementsMain["Missing"]);

			Assert.IsNull(Invoke(helper, "CompareElementsDMAs", data));
			Assert.IsNull(Invoke(helper, "CompareServicesDMAs", data));
			string elementReport = data.lDebugCompleetParts[0];
			string failedSection = elementReport.Substring(elementReport.IndexOf("------ Failed to parse (on both) ------", StringComparison.Ordinal));
			foreach (string name in new[] { "BadData", "Broken", "Missing" })
			{
				StringAssert.Contains(failedSection, Environment.NewLine + name + Environment.NewLine);
			}

			Assert.IsFalse(failedSection.Contains("Readable"));
			Assert.IsFalse(elementReport.Contains("Are In Sync!"));
			StringAssert.Contains(data.lDebugCompleetParts[1], "Failed to parse (on both)");
			StringAssert.Contains(data.lDebugCompleetParts[1], Environment.NewLine + "Svc" + Environment.NewLine);
		}

		[TestMethod]
		public void StandaloneSLNetComparison_ReportsUnparsedFoldersWithoutFalsePass()
		{
			// Clean parse keeps the original report shape: an empty inventory is in sync, a missing element is "Missing in Folder".
			string clean = Path.Combine(fixtureRoot, "clean");
			Directory.CreateDirectory(Path.Combine(clean, "Elements"));
			Directory.CreateDirectory(Path.Combine(clean, "Services"));
			var cleanData = new ScriptData(null);
			object cleanHelper = NewHelper(clean, null);
			Assert.IsNull(Invoke(cleanHelper, "GetElementsMain", cleanData));
			Assert.IsNull(Invoke(cleanHelper, "GetServicesMain", cleanData));
			Assert.IsNull(Invoke(cleanHelper, "CompareElementsWithSLNet", cleanData, SLNetElements()));
			Assert.IsNull(Invoke(cleanHelper, "CompareServiceWithSLNet", cleanData, SLNetServices()));
			WriteElement(clean, "Good", 3);
			Assert.IsNull(Invoke(cleanHelper, "GetElementsMain", cleanData));
			Assert.IsNull(Invoke(cleanHelper, "CompareElementsWithSLNet", cleanData, SLNetElements(El("Good", 3), El("Ghost", 99))));
			StringAssert.Contains(cleanData.lDebugCompleetParts[0], "SLNet And Folder Structure Are In Sync!");
			StringAssert.Contains(cleanData.lDebugCompleetParts[1], "SLNet And Folder Structure Are In Sync!");
			StringAssert.Contains(cleanData.lDebugCompleetParts[2], "Missing in Folder: " + Environment.NewLine + "Ghost" + Environment.NewLine);
			Assert.IsFalse(cleanData.lDebugCompleetParts[2].Contains("Failed to parse"));

			// "AAA_Bad" precedes "Renamed" in the folder order, so the ID fallback must step over a null entry before it reaches the valid match.
			string main = Path.Combine(fixtureRoot, "main");
			WriteElement(main, "AAA_Bad", 1);
			WriteElement(main, "Broken", 2);
			WriteElement(main, "Good", 3);
			WriteElement(main, "Orphan", 4);
			WriteElement(main, "Renamed", 5);
			File.WriteAllText(Path.Combine(main, "Elements", "AAA_Bad", "Element.xml"), "<Element dataMinerId=\"7\" id=\"x\" />");
			File.WriteAllText(Path.Combine(main, "Elements", "Broken", "Element.xml"), "<Element");
			string services = Path.Combine(main, "Services");
			WriteService(services, "AAA_SvcBad", 1);
			WriteService(services, "SvcRenamed", 5);
			File.Delete(Path.Combine(services, "AAA_SvcBad", "Service.xml"));

			var data = new ScriptData(null);
			object helper = NewHelper(main, null);
			Assert.IsNull(Invoke(helper, "GetElementsMain", data));
			Assert.IsNull(Invoke(helper, "GetServicesMain", data));
			Assert.IsNull(Invoke(helper, "CompareElementsWithSLNet", data, SLNetElements()));
			Assert.IsNull(Invoke(helper, "CompareElementsWithSLNet", data, SLNetElements(El("Broken", 2), El("Good", 3), El("NewName", 5), El("Ghost", 99))));
			Assert.IsNull(Invoke(helper, "CompareServiceWithSLNet", data, SLNetServices(Svc("AAA_SvcBad", 1), Svc("SvcNew", 5), Svc("SvcGhost", 99))));

			string emptyInventory = data.lDebugCompleetParts[0];
			StringAssert.Contains(emptyInventory, "Failed to parse: " + Environment.NewLine + "AAA_Bad" + Environment.NewLine + "Broken" + Environment.NewLine);
			StringAssert.Contains(emptyInventory, "Missing in SLNet: " + Environment.NewLine + "Good" + Environment.NewLine + "Orphan" + Environment.NewLine + "Renamed" + Environment.NewLine);

			string elements = data.lDebugCompleetParts[1];
			StringAssert.Contains(elements, "Failed to parse: " + Environment.NewLine + "AAA_Bad" + Environment.NewLine + "Broken" + Environment.NewLine);
			StringAssert.Contains(elements, "Not in Sync: " + Environment.NewLine + "NewName: Name|" + Environment.NewLine);
			StringAssert.Contains(elements, "Missing in SLNet: " + Environment.NewLine + "Orphan" + Environment.NewLine);
			StringAssert.Contains(elements, "No match among parsed folders (not comparable, a folder that failed to parse may hold it): " + Environment.NewLine + "Ghost" + Environment.NewLine);
			Assert.IsFalse(elements.Contains("Missing in Folder"));

			string servicesReport = data.lDebugCompleetParts[2];
			StringAssert.Contains(servicesReport, "Failed to parse: " + Environment.NewLine + "AAA_SvcBad" + Environment.NewLine);
			StringAssert.Contains(servicesReport, "Not in Sync: " + Environment.NewLine + "SvcNew: Name|" + Environment.NewLine);
			StringAssert.Contains(servicesReport, "No match among parsed folders (not comparable, a folder that failed to parse may hold it): " + Environment.NewLine + "SvcGhost" + Environment.NewLine);
			Assert.IsFalse(servicesReport.Contains("Missing in Folder"));
			Assert.IsFalse(servicesReport.Contains("Missing in SLNet"));

			Assert.AreEqual(3, data.lDebugCompleetParts.Count);
			Assert.IsFalse(data.lDebugCompleetParts.Any(p => p.Contains("Are In Sync!")));
			AssertFinding(data, "ElementDetails", Path.Combine(main, "Elements", "AAA_Bad", "Element.xml"), "FormatException");
			AssertFinding(data, "ElementDetails", Path.Combine(main, "Elements", "Broken", "Element.xml"), "XmlException");
			AssertFinding(data, "ServiceDetails", Path.Combine(services, "AAA_SvcBad", "Service.xml"), "FileNotFoundException");
		}

		[TestMethod]
		public void SyncInfoComparison_UnparsedFileIsNotPerformed_AndStandaloneSkipsBackup()
		{
			string main = Path.Combine(fixtureRoot, "main");
			string backup = Path.Combine(fixtureRoot, "backup");
			Directory.CreateDirectory(Path.Combine(main, "Files", "SyncInfo"));
			File.WriteAllText(WriteSync(backup), "<Changes>");

			var data = new ScriptData(null);
			object helper = NewHelper(main, backup);
			Assert.IsNull(Invoke(helper, "GetSyncFilesMain", data));
			Assert.IsNull(Invoke(helper, "GetSyncFilesBackup", data));
			Assert.IsNull(InvokeSync(helper, "CompareSyncFileMain", data));
			Assert.IsNull(InvokeSync(helper, "CompareSyncFileBackup", data));

			Assert.AreEqual(2, data.lDebugCompleetParts.Count);
			StringAssert.Contains(data.lDebugCompleetParts[0], "SYNC INFO COMPARISON NOT PERFORMED for the Main DMA");
			StringAssert.Contains(data.lDebugCompleetParts[1], "SYNC INFO COMPARISON NOT PERFORMED for the Backup DMA");
			Assert.IsFalse(data.lDebugCompleetParts.Any(p => p.Contains("Not checked")));
			AssertFinding(data, "SyncInfo", Path.Combine(main, "Files", "SyncInfo", SyncFileName), "FileNotFoundException");
			AssertFinding(data, "SyncInfo", Path.Combine(backup, "Files", "SyncInfo", SyncFileName), "XmlException");

			// A readable Main file is still compared; a standalone DMA has no Backup sync file, so that comparison is skipped.
			WriteSync(main);
			var standalone = new ScriptData(null);
			object standaloneHelper = NewHelper(main, null);
			Assert.IsNull(Invoke(standaloneHelper, "GetSyncFilesMain", standalone));
			Assert.IsNull(InvokeSync(standaloneHelper, "CompareSyncFileMain", standalone));
			Assert.IsNull(InvokeSync(standaloneHelper, "CompareSyncFileBackup", standalone));
			Assert.AreEqual(1, standalone.lDebugCompleetParts.Count);
			StringAssert.Contains(standalone.lDebugCompleetParts[0], "Not checked Other: 1");
			Assert.AreEqual(0, standalone.lErrors.Count, String.Join(Environment.NewLine, standalone.lErrors));

			// An unreadable sync file still throws and leaves no read-success default behind.
			var locked = new ScriptData(null);
			object lockedHelper = NewHelper(main, null);
			using (new FileStream(Path.Combine(main, "Files", "SyncInfo", SyncFileName), FileMode.Open, FileAccess.Read, FileShare.None))
			{
				Assert.IsInstanceOfType(Invoke(lockedHelper, "GetSyncFilesMain", locked), typeof(IOException));
			}

			Assert.IsNull(FolderHelperType.GetProperty("dictSyncEntriesMain").GetValue(lockedHelper));
		}

		[TestMethod]
		public void SyncInfoFolder_ConfirmedAbsentIsNotPerformed_OtherwiseInterrupts()
		{
			foreach (string side in new[] { "Main", "Backup" })
			{
				string main = Path.Combine(fixtureRoot, side, "main");
				string backup = Path.Combine(fixtureRoot, side, "backup");
				string basePath = side == "Main" ? main : backup;
				string files = Path.Combine(basePath, "Files");
				string syncFolder = Path.Combine(files, "SyncInfo");
				string syncFile = Path.Combine(syncFolder, SyncFileName);

				// Files is listed and holds no SyncInfo entry: only the optional comparison is skipped.
				Directory.CreateDirectory(files);
				var absent = new ScriptData(null);
				absent.SyncCheckStatus = ScriptData.StatusRunning;
				object helper = NewHelper(main, backup);
				Assert.IsNull(Invoke(helper, "GetSyncFiles" + side, absent), side);
				Assert.IsNull(InvokeSync(helper, "CompareSyncFile" + side, absent), side);
				AssertFinding(absent, "SyncInfo", syncFile, "DirectoryNotFoundException");
				Assert.AreEqual(1, absent.lErrors.Count, String.Join(Environment.NewLine, absent.lErrors));
				Assert.AreEqual(1, absent.lDebugCompleetParts.Count, side);
				StringAssert.Contains(absent.lDebugCompleetParts[0], "SYNC INFO COMPARISON NOT PERFORMED for the " + side + " DMA");
				Assert.AreEqual(ScriptData.StatusRunning, absent.SyncCheckStatus);

				// Files itself cannot be listed (missing here), so absence is not established.
				Directory.Delete(files);
				AssertSyncFolderInterrupts(side, main, backup, syncFile, "its parent folder " + files + " could not be listed (DirectoryNotFoundException)");

				// Files is an accessible, empty folder (so opening the sync file reports the missing SyncInfo folder), but listing it is denied
				// while its lazy enumeration runs: absence is not established. The failure is injected so it does not depend on the host's ACL behavior.
				Directory.CreateDirectory(files);
				Assert.IsFalse(Directory.EnumerateFileSystemEntries(files).Any(), side);
				var listings = new List<string>();
				bool enumerated = false;
				Func<string, string, SearchOption, IEnumerable<string>> deniedListing = (parent, name, option) =>
				{
					listings.Add(parent + "|" + name + "|" + option);
					return new[] { parent }.Select<string, string>(p =>
					{
						enumerated = true;
						throw new UnauthorizedAccessException("Access to the path '" + p + "' is denied.");
					});
				};
				AssertSyncFolderInterrupts(side, main, backup, syncFile, "its parent folder " + files + " could not be listed (UnauthorizedAccessException)", deniedListing);
				CollectionAssert.AreEqual(new[] { files + "|SyncInfo|" + SearchOption.TopDirectoryOnly }, listings, side);
				Assert.IsTrue(enumerated, side + ": the denial must occur while the listing is enumerated.");

				// A SyncInfo entry exists but the sync file cannot be reached through it.
				File.WriteAllText(syncFolder, "not a folder");
				AssertSyncFolderInterrupts(side, main, backup, syncFile, "an entry with that name exists in " + files + " but could not be read");
				File.Delete(syncFolder);

				// A locked sync file in an existing SyncInfo folder still interrupts, without the absence check.
				WriteSync(basePath);
				var locked = new ScriptData(null);
				locked.SyncCheckStatus = ScriptData.StatusRunning;
				Exception failure;
				using (new FileStream(syncFile, FileMode.Open, FileAccess.Read, FileShare.None))
				{
					failure = Invoke(NewHelper(main, backup), "GetSyncFiles" + side, locked);
				}

				Assert.AreEqual(typeof(IOException), failure.GetType(), side);
				Assert.AreEqual(1, locked.lErrors.Count, String.Join(Environment.NewLine, locked.lErrors));
				AssertUnreadableReported(locked, failure, "SyncInfo", syncFile);
			}
		}

		private static void AssertSyncFolderInterrupts(string side, string main, string backup, string syncFile, string reason, Func<string, string, SearchOption, IEnumerable<string>> listSyncInfoParent = null)
		{
			var data = new ScriptData(null);
			data.SyncCheckStatus = ScriptData.StatusRunning;
			object helper = NewHelper(main, backup, listSyncInfoParent);
			Exception failure = Invoke(helper, "GetSyncFiles" + side, data);

			Assert.IsInstanceOfType(failure, typeof(DirectoryNotFoundException), side + ": " + reason);
			Assert.IsNull(FolderHelperType.GetProperty("dictSyncEntries" + side).GetValue(helper), side);
			CollectionAssert.Contains(data.lErrors, "Could not confirm that the optional folder " + Path.GetDirectoryName(syncFile) + " is absent: " + reason + ".", String.Join(Environment.NewLine, data.lErrors));
			Assert.AreEqual(2, data.lErrors.Count, String.Join(Environment.NewLine, data.lErrors));
			AssertUnreadableReported(data, failure, "SyncInfo", syncFile);
		}

		private static void AssertUnreadableReported(ScriptData data, Exception failure, string kind, string file)
		{
			Assert.IsFalse(data.lErrors.Any(e => e.StartsWith("Failed to parse", StringComparison.Ordinal)), String.Join(Environment.NewLine, data.lErrors));
			CollectionAssert.Contains(data.lErrors, "Could not read " + kind + " for " + file + " -> " + failure.GetType().Name + "; the folders of this DMA cannot be compared.");

			// RetrieveInfoFromFolders wraps every non-control-flow failure through FromFailure, and Script.Run then marks the run as interrupted.
			string reason = Script.MarkInterrupted(data, FolderRetrievalException.FromFailure(data, 7, failure));
			string text = data.GetPreflightText() + data.GetErrorText();

			Assert.AreEqual(Script.InterruptedMessage, reason);
			Assert.AreEqual(ScriptData.StatusInterrupted, data.SyncCheckStatus);
			StringAssert.Contains(text, "Sync Check status: INTERRUPTED");
			StringAssert.Contains(text, "could not be retrieved or compared (" + failure.GetType().Name + ")");
			Assert.IsFalse(text.Contains("COMPLETED"));
		}

		private static void AssertFinding(ScriptData data, string kind, string file, string exceptionType)
		{
			string prefix = "Failed to parse " + kind + " for " + file + " -> " + exceptionType + ": ";
			Assert.AreEqual(1, data.lErrors.Count(e => e.StartsWith(prefix, StringComparison.Ordinal)), prefix + Environment.NewLine + String.Join(Environment.NewLine, data.lErrors));
		}

		private static object NewHelper(string main, string backup, Func<string, string, SearchOption, IEnumerable<string>> listSyncInfoParent = null)
		{
			object helper = Activator.CreateInstance(FolderHelperType, 7, "192.0.2.1", backup == null ? null : "192.0.2.2", "MainHost", backup == null ? null : "BackupHost", String.Empty, "u", "not-a-real-password", false, listSyncInfoParent);
			FolderHelperType.GetProperty("basePathMain").SetValue(helper, main);
			FolderHelperType.GetProperty("basePathBackup").SetValue(helper, backup);
			return helper;
		}

		private static Exception Invoke(object helper, string method, ScriptData data, params object[] args)
		{
			MethodInfo info = FolderHelperType.GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
			Assert.IsNotNull(info, method);
			try
			{
				info.Invoke(helper, new object[] { data }.Concat(args).ToArray());
				return null;
			}
			catch (TargetInvocationException ex)
			{
				return ex.InnerException;
			}
		}

		private static Exception InvokeSync(object helper, string method, ScriptData data)
		{
			// The found services/elements only drive the entry-by-entry checks; empty inventories are enough here.
			System.Reflection.ParameterInfo[] parameters = FolderHelperType.GetMethod(method).GetParameters();
			return Invoke(helper, method, data, Activator.CreateInstance(parameters[1].ParameterType), Activator.CreateInstance(parameters[2].ParameterType));
		}

		private static LiteElementInfoEvent El(string name, int id)
		{
			return new LiteElementInfoEvent { DataMinerID = 7, HostingAgentID = 7, ElementID = id, Protocol = "P", ProtocolVersion = "1.0.0.1", Name = name };
		}

		private static LiteServiceInfoEvent Svc(string name, int id)
		{
			return new LiteServiceInfoEvent { DataMinerID = 7, HostingAgentID = 7, ID = id, Name = name };
		}

		private static IDictionary SLNetElements(params LiteElementInfoEvent[] elements)
		{
			return SLNetInventory("ElementHelper+ScriptElement", elements, e => e.DataMinerID + "/" + e.ElementID);
		}

		private static IDictionary SLNetServices(params LiteServiceInfoEvent[] services)
		{
			return SLNetInventory("ServiceHelper+ScriptService", services, s => s.DataMinerID + "/" + s.ID);
		}

		private static IDictionary SLNetInventory<T>(string typeName, T[] events, Func<T, string> key)
		{
			Type type = typeof(DMSHelper2).Assembly.GetType("Skyline.Automation.Testing." + typeName, true);
			var inventory = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), type));
			foreach (T e in events)
			{
				inventory[key(e)] = type.GetConstructor(new[] { typeof(T) }).Invoke(new object[] { e });
			}

			return inventory;
		}

		private static string WriteElement(string basePath, string name, int id)
		{
			return WriteFile(
				Path.Combine(basePath, "Elements", name, "Element.xml"),
				"<Element dataMinerId=\"7\" id=\"" + id + "\"><Name>" + name + "</Name><Protocol><Name>P</Name><Version>1.0.0.1</Version></Protocol><Properties><Property name=\"a\" value=\"b\" /></Properties></Element>");
		}

		private static string WriteService(string folder, string name, int id)
		{
			return WriteFile(Path.Combine(folder, name, "Service.xml"), "<Service dmaid=\"7\" id=\"" + id + "\" name=\"" + name + "\"><Properties /></Service>");
		}

		private static string WriteSync(string basePath)
		{
			return WriteFile(Path.Combine(basePath, "Files", "SyncInfo", SyncFileName), "<Changes><Change type=\"update\" time=\"2026-01-01 00:00:00#000\" file=\"x.xml\" /></Changes>");
		}

		private static string WriteFile(string path, string content)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			File.WriteAllText(path, content);
			return path;
		}
	}

	/// <summary>
	/// Runs the WMI helper in real local Windows PowerShell 5.1 processes. Invoke-WmiMethod is replaced by a local function
	/// (functions take precedence over cmdlets), or the worker stops before any WMI call, so no remote host is contacted.
	/// </summary>
	[TestClass]
	public class WmiHelperTests
	{
		private const string Values = "$v=@{'Default'='0409';'ACP'='1252';'TimeZoneKeyName'='UTC'}[$ArgumentList[2]];";

		[TestMethod]
		public void Helper_UnicodeAndNewlineCredentials_TravelOnlyThroughStandardInput()
		{
			string user = "CORP\\\u00fcn\u00ef\"co'de|x";
			string password = "p\u00e4|ss\r\nwo\"rd' \u20ac\uD83D\uDE00";
			string fake = "function Invoke-WmiMethod{param($ComputerName,$Credential,$Authentication,$Impersonation,$Namespace,$Class,$Name,$ArgumentList)"
				+ "$h=[BitConverter]::ToString((New-Object Security.Cryptography.SHA256Managed).ComputeHash([Text.Encoding]::UTF8.GetBytes($Credential.UserName+[char]10+$Credential.GetNetworkCredential().Password)));"
				+ Values
				+ "if($h -ne '" + Hash(user + "\n" + password) + "' -or $Authentication -ne 'PacketPrivacy' -or $Impersonation -ne 'Impersonate' -or $ComputerName -cne 'host-a.example' -or $Namespace -ne 'root\\default'){$v=$null};"
				+ "if($v -eq $null){[pscustomobject]@{ReturnValue=5}}else{[pscustomobject]@{ReturnValue=0;sValue=$v}}};";
			HelperCommand command = WithFake(fake);

			HelperRunResult run = HelperProcessRunner.Run(command, WmiHelperRegistryReader.BuildRequest("host-a.example", user, password), TimeSpan.FromSeconds(60));
			Assert.IsTrue(run.TransportSucceeded, "The worker reads the whole request, so the real transport must be clean.");
			RegionalObservation observation = RegionalSettingsReader.Read(new RegionalTarget { Address = "host-a.example" }, "test", WmiHelperRegistryReader.FromRun(run, "host-a.example", TimeSpan.FromSeconds(60)));

			Assert.AreEqual(0x409, observation.Lcid, Errors(observation));
			Assert.AreEqual(1252, observation.Acp);
			Assert.AreEqual("UTC", observation.TimeZoneId);
			Assert.IsFalse(WmiHelperRegistryReader.WorkerScript.Contains("\""), "The worker script is passed as one double-quoted argument.");
			foreach (string secret in new[] { "co'de", "p\u00e4", "wo\"rd" })
			{
				Assert.IsFalse(command.Arguments.Contains(secret));
				Assert.IsFalse(run.Output.Contains(secret));
			}

			Assert.ThrowsException<RegistryReadException>(() => WmiHelperRegistryReader.BuildRequest("host-a.example", user, "bad\uD800"));
		}

		[TestMethod]
		public void Helper_StallingHost_IsStoppedAndTheNextHostIsStillRead()
		{
			HelperCommand command = WithFake("function Invoke-WmiMethod{param($ComputerName,$Credential,$Authentication,$Impersonation,$Namespace,$Class,$Name,$ArgumentList)"
				+ "if($ComputerName -eq 'stall.example'){Start-Sleep -Seconds 600};" + Values + "[pscustomobject]@{ReturnValue=0;sValue=$v}};");
			var routed = new List<RoutedTarget>
			{
				new RoutedTarget { Target = new RegionalTarget { Address = "stall.example" }, Route = ReadRoute.Remote, UserName = "u" },
				new RoutedTarget { Target = new RegionalTarget { Address = "ok.example" }, Route = ReadRoute.Remote, UserName = "u" },
			};
			var stopwatch = System.Diagnostics.Stopwatch.StartNew();

			var observations = RegionalSettingsCollector.ReadAll(
				routed,
				() => { throw new InvalidOperationException(); },
				t => WmiHelperRegistryReader.Open(command, t.Target.Address, t.UserName, "pw", TimeSpan.FromSeconds(8)),
				() => stopwatch.Elapsed,
				TimeSpan.FromMinutes(10));
			stopwatch.Stop();

			StringAssert.Contains(observations[0].HostError, "did not finish within 8 seconds and was stopped");
			Assert.AreEqual(1252, observations[1].Acp);
			Assert.IsTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(40), stopwatch.Elapsed.ToString());

			HelperRunResult run = HelperProcessRunner.Run(command, WmiHelperRegistryReader.BuildRequest("stall.example", "u", "pw"), TimeSpan.FromSeconds(5));
			Assert.IsTrue(run.TimedOut);
			Assert.IsFalse(run.StopUnconfirmed);
			AssertProcessGone(run.ProcessId);
		}

		[TestMethod]
		public void Helper_BlockedInputAndFloodedErrorStream_DoNotHang()
		{
			HelperCommand command = WmiHelperRegistryReader.DefaultCommand();
			command.Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"1..5000 | ForEach-Object { [Console]::Error.WriteLine('x' * 500) }; Start-Sleep -Seconds 600\"";
			var stopwatch = System.Diagnostics.Stopwatch.StartNew();

			HelperRunResult run = HelperProcessRunner.Run(command, new byte[8 * 1024 * 1024], TimeSpan.FromSeconds(10));

			Assert.IsTrue(run.TimedOut);
			Assert.IsFalse(run.StopUnconfirmed);
			Assert.IsFalse(run.TransportSucceeded, "The blocked request was never delivered.");
			Assert.IsTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(30), stopwatch.Elapsed.ToString());
			AssertProcessGone(run.ProcessId);
		}

		[TestMethod]
		public void Helper_UnavailableInvalidOrPartialOutput_IsAWarning()
		{
			TimeSpan limit = TimeSpan.FromSeconds(60);
			const string P = WmiHelperRegistryReader.Protocol + "|";
			string begin = P + "BEGIN|" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("h.example")) + "\n";
			Func<string, int, string> hostError = (output, exitCode) =>
			{
				try
				{
					// Models a run whose request was delivered and whose output streams were read to their end; only the exit code and output vary.
					WmiHelperRegistryReader.FromRun(new HelperRunResult { Exited = true, ExitCode = exitCode, Output = output, TransportSucceeded = true }, "h.example", limit);
					return null;
				}
				catch (RegistryReadException ex)
				{
					return ex.Message;
				}
			};

			HelperRunResult missing = HelperProcessRunner.Run(new HelperCommand { FileName = @"C:\Windows\System32\SyncCheckMissingHelper.exe", Arguments = String.Empty }, new byte[0], limit);
			StringAssert.Contains(Assert.ThrowsException<RegistryReadException>(() => WmiHelperRegistryReader.FromRun(missing, "h.example", limit)).Message, "could not be started");

			StringAssert.Contains(hostError("garbage\n", 0), "unexpected output");
			StringAssert.Contains(hostError(begin.Replace("aC5leGFtcGxl", "b3RoZXI="), 0), "does not belong to this host");
			StringAssert.Contains(hostError(P + "FATAL|PSSecurityException\n", 4), "AppLocker");
			StringAssert.Contains(hostError(begin + P + "LOCALE|OK|MDQwOQ==\n" + P + "END\n", 0), "unexpected output");
			StringAssert.Contains(hostError(begin + P + "LOCALE|OK|MDQwOQ==\n" + P + "LOCALE|OK|MDQwOQ==\n", 5), "unexpected output");
			StringAssert.Contains(hostError(begin, 5), "exit code 5");
			StringAssert.Contains(hostError(begin + P + "LOCALE|OK|MDQwOQ==\n" + P + "ACP|OK|MTI1Mg", 5), "exit code 5");

			string complete = begin + P + "LOCALE|OK|MDQwOQ==\n" + P + "ACP|OK|MTI1Mg==\n" + P + "TZ|OK|VVRD\n" + P + "END\n";
			Assert.IsNotNull(hostError(complete, 3), "Complete output followed by a failing exit must not be used.");
			Assert.IsNull(hostError(complete, 0));
		}

		[TestMethod]
		public void Helper_CompleteOutputThenStallOrFailingExit_IsNotUsed()
		{
			HelperCommand command = WmiHelperRegistryReader.DefaultCommand();
			AssumeAvailable(command);
			const string P = WmiHelperRegistryReader.Protocol + "|";
			string lines = P + "BEGIN|" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("h.example")) + "`n" + P + "LOCALE|OK|MDQwOQ==`n" + P + "ACP|OK|MTI1Mg==`n" + P + "TZ|OK|VVRD`n" + P + "END`n";
			TimeSpan limit = TimeSpan.FromSeconds(8);
			byte[] request = WmiHelperRegistryReader.BuildRequest("h.example", "u", "pw");

			command.Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"[Console]::Out.Write(\\\"" + lines + "\\\"); [Console]::Out.Flush(); Start-Sleep -Seconds 600\"";
			var stopwatch = System.Diagnostics.Stopwatch.StartNew();
			HelperRunResult stalled = HelperProcessRunner.Run(command, request, limit);
			stopwatch.Stop();

			Assert.IsTrue(stalled.TimedOut);
			StringAssert.Contains(stalled.Output, P + "END");
			Assert.IsTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(30), stopwatch.Elapsed.ToString());
			AssertProcessGone(stalled.ProcessId);
			StringAssert.Contains(Assert.ThrowsException<RegistryReadException>(() => WmiHelperRegistryReader.FromRun(stalled, "h.example", limit)).Message, "was stopped, so its output was not used");

			command.Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"[Console]::Out.Write(\\\"" + lines + "\\\"); exit 3\"";
			HelperRunResult failed = HelperProcessRunner.Run(command, request, limit);

			Assert.AreEqual(3, failed.ExitCode);
			StringAssert.Contains(failed.Output, P + "END");
			StringAssert.Contains(Assert.ThrowsException<RegistryReadException>(() => WmiHelperRegistryReader.FromRun(failed, "h.example", limit)).Message, "exit code 3");
		}

		[TestMethod]
		public void Helper_UnreadRequestThenFullSuccessOutputAndCleanExit_IsNotUsed()
		{
			HelperCommand command = WmiHelperRegistryReader.DefaultCommand();
			AssumeAvailable(command);
			const string P = WmiHelperRegistryReader.Protocol + "|";
			string lines = P + "BEGIN|" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("h.example")) + "`n" + P + "LOCALE|OK|MDQwOQ==`n" + P + "ACP|OK|MTI1Mg==`n" + P + "TZ|OK|VVRD`n" + P + "END`n";
			TimeSpan limit = TimeSpan.FromSeconds(30);

			// The child never reads standard input. The request is larger than the pipe buffer, so writing it can only fail once the child has gone.
			byte[] header = WmiHelperRegistryReader.BuildRequest("h.example", "u", "pw");
			byte[] request = new byte[header.Length + (4 * 1024 * 1024)];
			Buffer.BlockCopy(header, 0, request, 0, header.Length);
			command.Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"[Console]::Out.Write(\\\"" + lines + "\\\"); [Console]::Out.Flush(); exit 0\"";
			var stopwatch = System.Diagnostics.Stopwatch.StartNew();

			HelperRunResult run = HelperProcessRunner.Run(command, request, limit);
			stopwatch.Stop();

			Assert.IsTrue(run.Exited);
			Assert.IsFalse(run.TimedOut);
			Assert.IsFalse(run.StopUnconfirmed);
			Assert.AreEqual(0, run.ExitCode);
			Assert.IsTrue(run.Output.EndsWith(P + "END\n", StringComparison.Ordinal), run.Output);
			Assert.IsFalse(run.TransportSucceeded, "The request was not delivered, so the transport must not look clean.");
			Assert.IsTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(25), stopwatch.Elapsed.ToString());
			AssertProcessGone(run.ProcessId);

			string message = Assert.ThrowsException<RegistryReadException>(() => WmiHelperRegistryReader.FromRun(run, "h.example", limit)).Message;
			Assert.AreEqual(WmiHelperRegistryReader.TransportFailedMessage, message);
		}

		[TestMethod]
		public void FromRun_AnythingAfterOrInsteadOfACompleteFinalLine_IsNotUsed()
		{
			const string P = WmiHelperRegistryReader.Protocol + "|";
			string complete = P + "BEGIN|aC5leGFtcGxl\n" + P + "LOCALE|OK|MDQwOQ==\n" + P + "ACP|OK|MTI1Mg==\n" + P + "TZ|OK|VVRD\n" + P + "END\n";

			Assert.IsNull(HostError(complete, 0, transportSucceeded: true));
			Assert.IsNull(HostError(complete.Replace("\n", "\r\n"), 0, transportSucceeded: true), "The CRLF output of the real worker must be accepted.");
			foreach (string output in new[] { complete + "junk", complete + "junk\n", complete + "\n", complete + "\r\n", complete + P + "END\n", complete.Substring(0, complete.Length - 1), complete.Replace("\n", "\r\r\n") })
			{
				StringAssert.Contains(HostError(output, 0, transportSucceeded: true), "unexpected output", output);
			}

			StringAssert.Contains(HostError(complete + "junk", 3, transportSucceeded: true), "exit code 3", "A failing exit keeps its diagnostic.");
			StringAssert.Contains(HostError(complete + "junk", 0, transportSucceeded: false, timedOut: true), "was stopped", "A timeout keeps its diagnostic.");
		}

		[TestMethod]
		public void FromRun_TransportFailure_IsAWarningAndKeepsMoreSpecificDiagnostics()
		{
			const string P = WmiHelperRegistryReader.Protocol + "|";
			string complete = P + "BEGIN|aC5leGFtcGxl\n" + P + "LOCALE|OK|MDQwOQ==\n" + P + "ACP|OK|MTI1Mg==\n" + P + "TZ|OK|VVRD\n" + P + "END\n";
			TimeSpan limit = TimeSpan.FromSeconds(60);

			Assert.AreEqual(WmiHelperRegistryReader.TransportFailedMessage, HostError(complete, 0, transportSucceeded: false));
			Assert.AreEqual(WmiHelperRegistryReader.TransportFailedMessage, HostError(complete, 0, transportSucceeded: new HelperRunResult().TransportSucceeded), "A result that does not establish the transport must not look clean.");
			StringAssert.Contains(HostError(complete, 3, transportSucceeded: false), "exit code 3");
			StringAssert.Contains(HostError(complete, 0, transportSucceeded: false, timedOut: true), "was stopped");
			StringAssert.Contains(HostError(P + "FATAL|NoInput\n", 3, transportSucceeded: false), "stopped before reading this host (NoInput)");
			StringAssert.Contains(Assert.ThrowsException<RegistryReadException>(() => WmiHelperRegistryReader.FromRun(new HelperRunResult { StartError = "Win32 error 2" }, "h.example", limit)).Message, "could not be started");
			StringAssert.Contains(Assert.ThrowsException<RegistryReadException>(() => WmiHelperRegistryReader.FromRun(new HelperRunResult { Exited = true, ExitCode = 0, OutputTooLarge = true }, "h.example", limit)).Message, "unexpected output");
			Assert.IsFalse(WmiHelperRegistryReader.TransportFailedMessage.Contains("pw"));
		}

		[TestMethod]
		public void Open_NonUnicastOrLocalNameAddress_IsRejectedBeforeAnyProcessStarts()
		{
			var missing = new HelperCommand { FileName = @"C:\Windows\System32\SyncCheckMissingHelper.exe", Arguments = String.Empty };
			Func<string, string> openError = address =>
				Assert.ThrowsException<RegistryReadException>(() => WmiHelperRegistryReader.Open(missing, address, "SyncCheckTestUser", "not-a-real-password", TimeSpan.FromSeconds(5)), address).Message;

			foreach (string address in new[] { "localhost", "LocalHost.", "db.localhost", "127.0.0.1", "127.1.2.3", "::1", "::1%3", "0.0.0.0", "::", "::%3", "::ffff:127.0.0.1", "::ffff:0.0.0.0", "255.255.255.255", "224.0.0.1", "239.255.255.250", "ff02::1", "010.0.0.1" })
			{
				string message = openError(address);
				StringAssert.StartsWith(message, "not read: the host address", address);
				Assert.IsFalse(message.Contains("could not be started"), address + ": no process may be started for this address.");
			}

			StringAssert.Contains(openError("10.0.0.1"), "could not be started", "A unicast address passes the address checks.");
			StringAssert.Contains(openError("fe80::1%3"), "could not be started", "A scoped unicast IPv6 address passes the address checks.");
		}

		[TestMethod]
		public void Helper_ProductionWorker_ReportsFatalAndPerFieldWmiErrorsWithoutRemoteCalls()
		{
			TimeSpan limit = TimeSpan.FromSeconds(60);
			HelperCommand production = WmiHelperRegistryReader.DefaultCommand();
			AssumeAvailable(production);

			// The worker refuses the host itself before any WMI call: no Invoke-WmiMethod (real or fake) is reached.
			HelperRunResult badHost = HelperProcessRunner.Run(production, WmiHelperRegistryReader.BuildRequest(" bad", "SyncCheckTestUser", "not-a-real-password"), limit);
			StringAssert.Contains(Assert.ThrowsException<RegistryReadException>(() => WmiHelperRegistryReader.FromRun(badHost, " bad", limit)).Message, "stopped before reading this host (BadHost)");

			HelperCommand denied = WithFake("function Invoke-WmiMethod{param($ComputerName,$Credential,$Authentication,$Impersonation,$Namespace,$Class,$Name,$ArgumentList)"
				+ "throw (New-Object System.UnauthorizedAccessException 'denied')};");
			var reader = WmiHelperRegistryReader.Open(denied, "host-a.example", "SyncCheckTestUser", "not-a-real-password", limit);
			RegionalObservation observation = RegionalSettingsReader.Read(new RegionalTarget { Address = "host-a.example" }, "test", reader);

			StringAssert.Contains(observation.LocaleError, "WMI call failed: UnauthorizedAccessException 0x80070005");
			StringAssert.Contains(observation.AcpError, "an earlier WMI call to this host failed");
			StringAssert.Contains(observation.TimeZoneError, "an earlier WMI call to this host failed");
			Assert.IsFalse(Errors(observation).Contains("not-a-real-password"));

			// Host 10.0.0.1 is denied on its first field; host 10.0.0.2 returns the locale, then is denied on the code page.
			HelperCommand mixed = WithFake("function Invoke-WmiMethod{param($ComputerName,$Credential,$Authentication,$Impersonation,$Namespace,$Class,$Name,$ArgumentList)"
				+ "if($ComputerName -eq '10.0.0.1' -or $ArgumentList[2] -ne 'Default'){throw (New-Object System.UnauthorizedAccessException 'denied')};"
				+ Values + "[pscustomobject]@{ReturnValue=0;sValue=$v}};");
			var topology = RegionalTopologyBuilder.Build(new[] { SwarmingGateTests.Agent(1, "A", ip: "10.0.0.1"), SwarmingGateTests.Agent(2, "B", ip: "10.0.0.2") });
			var routed = topology.Targets.Select(t => new RoutedTarget { Target = t, Route = ReadRoute.Remote, UserName = "SyncCheckTestUser" }).ToList();
			var observations = RegionalSettingsCollector.ReadAll(
				routed,
				() => { throw new InvalidOperationException(); },
				t => WmiHelperRegistryReader.Open(mixed, t.Target.Address, t.UserName, "not-a-real-password", limit),
				() => TimeSpan.Zero,
				TimeSpan.FromMinutes(10));
			List<string> lines = RegionalReport.Format(topology, observations, new List<string>());
			string report = String.Join(Environment.NewLine, lines);

			RegionalObservation deniedHost = observations.Single(o => o.Target.Address == "10.0.0.1");
			RegionalObservation partialHost = observations.Single(o => o.Target.Address == "10.0.0.2");
			Assert.IsNull(deniedHost.HostError, report);
			Assert.IsNull(partialHost.HostError, report);
			int deniedLine = lines.IndexOf("[" + deniedHost.Target.Label + "] not read via " + WmiHelperRegistryReader.Method);
			Assert.IsTrue(deniedLine > 0, report);
			Assert.IsFalse(lines.Any(l => l.StartsWith("[" + deniedHost.Target.Label + "] read via", StringComparison.Ordinal)), report);
			Assert.AreEqual("    WARNING: System locale unavailable: " + deniedHost.LocaleError, lines[deniedLine + 1], report);
			Assert.AreEqual("    WARNING: ANSI code page unavailable: " + deniedHost.AcpError, lines[deniedLine + 2], report);
			Assert.AreEqual("    WARNING: Time zone ID unavailable: " + deniedHost.TimeZoneError, lines[deniedLine + 3], report);

			int partial = lines.IndexOf("[" + partialHost.Target.Label + "] read via " + WmiHelperRegistryReader.Method);
			Assert.IsTrue(partial > 0, report);
			StringAssert.StartsWith(lines[partial + 1], "    System locale: 0x0409 (", report);
			StringAssert.Contains(lines[partial + 2], "    WARNING: ANSI code page unavailable: WMI call failed: UnauthorizedAccessException 0x80070005", report);
			StringAssert.Contains(lines[partial + 3], "    WARNING: Time zone ID unavailable: not read: an earlier WMI call to this host failed", report);
			Assert.AreEqual(1, lines.Count(l => l.StartsWith("WARNING: System locale: 0x0409 on 1 host(s); not verified on 1 host(s): ", StringComparison.Ordinal)), report);
			Assert.IsTrue(lines.Contains("WARNING: ANSI code page: not available on any host; nothing was compared."), report);
			Assert.IsTrue(lines.Contains("WARNING: Time zone ID: not available on any host; nothing was compared."), report);
			Assert.AreEqual("Regional settings: 8 warning(s). Warnings do not stop the sync check and nothing is changed on any host.", lines[0], report);
			Assert.IsFalse(report.Contains("not-a-real-password"));
		}

		private static string HostError(string output, int exitCode, bool transportSucceeded, bool timedOut = false)
		{
			try
			{
				WmiHelperRegistryReader.FromRun(new HelperRunResult { Exited = !timedOut, TimedOut = timedOut, ExitCode = timedOut ? (int?)null : exitCode, Output = output, TransportSucceeded = transportSucceeded }, "h.example", TimeSpan.FromSeconds(60));
				return null;
			}
			catch (RegistryReadException ex)
			{
				return ex.Message;
			}
		}

		private static HelperCommand WithFake(string fake)
		{
			HelperCommand command = WmiHelperRegistryReader.DefaultCommand();
			AssumeAvailable(command);
			Assert.IsFalse(fake.Contains("\""));
			command.Arguments = command.Arguments.Replace("-Command \"", "-Command \"" + fake);
			return command;
		}

		private static void AssumeAvailable(HelperCommand command)
		{
			if (!System.IO.File.Exists(command.FileName))
			{
				Assert.Inconclusive("Windows PowerShell 5.1 is not available: " + command.FileName);
			}
		}

		private static void AssertProcessGone(int processId)
		{
			Assert.AreNotEqual(0, processId);
			try
			{
				using (var process = System.Diagnostics.Process.GetProcessById(processId))
				{
					Assert.IsTrue(process.HasExited || !process.ProcessName.Equals("powershell", StringComparison.OrdinalIgnoreCase), "The helper process is still running.");
				}
			}
			catch (ArgumentException)
			{
				// The process no longer exists.
			}
		}

		private static string Errors(RegionalObservation observation)
		{
			return String.Join("; ", new[] { observation.LocaleError, observation.AcpError, observation.TimeZoneError }.Where(e => e != null));
		}

		private static string Hash(string text)
		{
			using (var sha = System.Security.Cryptography.SHA256.Create())
			{
				return BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text)));
			}
		}
	}
}
