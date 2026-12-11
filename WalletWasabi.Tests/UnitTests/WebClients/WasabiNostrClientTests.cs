using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Collections;
using Nostra;
using WalletWasabi.Tests.UnitTests.Services;
using WalletWasabi.WebClients;
using Xunit;
using static WalletWasabi.Discoverability.NostrExtensions;
using SecretKey = Nostra.SecretKeyModule;
using Events = Nostra.EventModule;

namespace WalletWasabi.Tests.UnitTests.WebClients;

public class WasabiNostrClientTests
{
	[Fact]
	public async Task IgnoresEventsFromUnknownPubkeysAsync()
	{
		// Arrange
		var unknownSecretKey = SecretKey.CreateRandom();

		using var nostrClient = new TestableNostrClient([], manualMode: true);
		using var wasabiClient = new WasabiNostrClient(nostrClient, TestableNostrClient.TestNPub);

		await wasabiClient.ConnectAndSubscribeAsync(CancellationToken.None);

		// Act - simulate receiving an event from an unknown pubkey
		var tags = ListModule.OfSeq([CreateTag("version", "99.0.0")]);
		var unsignedEvent = Events.Create(Kind.Text, tags, "");
		var eventFromUnknown = Events.Sign(unknownSecretKey, unsignedEvent);

		nostrClient.SimulateEventsReceived([eventFromUnknown]);
		nostrClient.SimulateEoseReceived();

		// Assert - channel should be completed with no items
		var releases = new List<ReleaseInfo>();
		await foreach (var release in wasabiClient.EventsReader.ReadAllAsync())
		{
			releases.Add(release);
		}

		Assert.Empty(releases);
	}

	[Fact]
	public async Task AcceptsEventsFromWasabiTeamPubkeyAsync()
	{
		// Arrange - TestNPub plays the role of the Wasabi team pubkey.
		using var nostrClient = new TestableNostrClient([], manualMode: true);
		using var wasabiClient = new WasabiNostrClient(nostrClient, TestableNostrClient.TestNPub);

		await wasabiClient.ConnectAndSubscribeAsync(CancellationToken.None);

		// Act - simulate receiving an event signed by the trusted (team) key
		var tags = ListModule.OfSeq([CreateTag("version", "2.5.0")]);
		var unsignedEvent = Events.Create(Kind.Text, tags, "");
		var eventFromWasabi = Events.Sign(TestableNostrClient.TestSecretKey, unsignedEvent);

		nostrClient.SimulateEventsReceived([eventFromWasabi]);
		nostrClient.SimulateEoseReceived();

		// Assert - should have received the release info
		var releases = new List<ReleaseInfo>();
		await foreach (var release in wasabiClient.EventsReader.ReadAllAsync())
		{
			releases.Add(release);
		}

		Assert.Single(releases);
		Assert.Equal(new Version(2, 5, 0), releases[0].Version);
	}

	[Fact]
	public async Task FiltersOutEventsFromWrongPubkeyWhileAcceptingValidOnesAsync()
	{
		// Arrange
		var unknownSecretKey = SecretKey.CreateRandom();

		using var nostrClient = new TestableNostrClient([], manualMode: true);
		using var wasabiClient = new WasabiNostrClient(nostrClient, TestableNostrClient.TestNPub);

		await wasabiClient.ConnectAndSubscribeAsync(CancellationToken.None);

		// Act - simulate receiving mixed events: one from an unknown key, one from the trusted (team) key
		var tags1 = ListModule.OfSeq([CreateTag("version", "99.0.0")]);
		var unsignedEvent1 = Events.Create(Kind.Text, tags1, "");
		var eventFromUnknown = Events.Sign(unknownSecretKey, unsignedEvent1);

		var tags2 = ListModule.OfSeq([CreateTag("version", "2.6.0")]);
		var unsignedEvent2 = Events.Create(Kind.Text, tags2, "");
		var eventFromWasabi = Events.Sign(TestableNostrClient.TestSecretKey, unsignedEvent2);

		nostrClient.SimulateEventsReceived([eventFromUnknown, eventFromWasabi]);
		nostrClient.SimulateEoseReceived();

		// Assert - should only have the legitimate release
		var releases = new List<ReleaseInfo>();
		await foreach (var release in wasabiClient.EventsReader.ReadAllAsync())
		{
			releases.Add(release);
		}

		Assert.Single(releases);
		Assert.Equal(new Version(2, 6, 0), releases[0].Version);
	}
}
