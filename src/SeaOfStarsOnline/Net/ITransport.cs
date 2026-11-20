using System;

namespace SeaOfStarsOnline.Net;

/// <summary>One received datagram. <see cref="Reliable"/> is the sender's intent, not a delivery
/// guarantee the transport itself enforces for the mock path.</summary>
public readonly struct Envelope
{
    public Envelope(ulong peer, byte channel, bool reliable, byte[] payload)
    {
        Peer = peer;
        Channel = channel;
        Reliable = reliable;
        Payload = payload;
    }

    public ulong Peer { get; }
    public byte Channel { get; }
    public bool Reliable { get; }
    public byte[] Payload { get; }
}

/// <summary>
/// Narrow transport contract shared by the real Steam relay (ISteamNetworkingMessages through the
/// flat C API) and the lab mock (localhost UDP with fake SteamIDs). Everything above this line is
/// transport-agnostic so the two-client test exercises the same session/sync code as a real game.
/// </summary>
public interface ITransport : IDisposable
{
    string Kind { get; }
    ulong LocalId { get; }
    bool Ready { get; }
    string Status { get; }

    /// <summary>Creates a friends-only lobby tagged with <paramref name="lobbyKey"/> and starts
    /// advertising. Returns false and sets <see cref="Status"/> on failure.</summary>
    bool Host(string lobbyKey);

    /// <summary>Joins a lobby by id (Steam lobby id, or the mock's deterministic id).</summary>
    bool Join(string lobbyId);

    /// <summary>Current lobby id while hosting or joined, else null.</summary>
    string? LobbyId { get; }

    /// <summary>Pumps transport work: session accepts, receives, retransmits, membership refresh.</summary>
    void Poll();

    void Send(ulong peer, byte channel, bool reliable, byte[] payload);

    /// <summary>Peers currently in the lobby, including self.</summary>
    ulong[] Members { get; }

    /// <summary>True when this peer is the lobby owner.</summary>
    bool IsOwner { get; }

    /// <summary>Invites the owner's friends who are running the same mod: overlay dialog plus the
    /// Steam invite API. Mock: no-op that logs.</summary>
    void InviteFriends();

    event Action<Envelope>? Received;
}
