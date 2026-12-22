namespace Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Connection
{
	using System;
	using System.Collections.Concurrent;
	using System.Collections.Generic;
	using System.Linq;
	using System.Reflection;
	using System.Threading;

	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Async;
	using Skyline.DataMiner.Net.ManagerStore;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.SubscriptionFilters;

	/// <summary>
	/// Wraps a connection and counts the round-trips to DataMiner that pass through it, so tests can verify how the number
	/// of backend calls of an operation grows with the amount of data, and estimate its duration on a system with a known
	/// latency per call (for example a DataMiner as a Service system with cloud storage).
	/// </summary>
	/// <remarks>
	/// <para>Every call of <see cref="HandleMessage"/>, <see cref="HandleMessages"/> or <see cref="HandleSingleResponseMessage"/>
	/// is one round-trip; a call with several messages is one round-trip with several messages. Paged reads count one
	/// round-trip per page. Messages sent through <see cref="Async"/> and subscriptions are not counted.</para>
	/// <para>Works on any connection: the in-memory simulation for fast, deterministic tests, or a connection to a real
	/// DataMiner System for integration tests.</para>
	/// </remarks>
	public sealed class RoundTripCountingConnection : IConnection
	{
		private static readonly Lazy<IReadOnlyDictionary<string, string>> DomDefinitionNames = new Lazy<IReadOnlyDictionary<string, string>>(ReadDomDefinitionNames);

		private readonly IConnection inner;
		private readonly ConcurrentDictionary<string, int> messagesByKind = new ConcurrentDictionary<string, int>();
		private int roundTrips;
		private int messages;

		/// <summary>
		/// Initializes a new instance of the <see cref="RoundTripCountingConnection"/> class.
		/// </summary>
		/// <param name="inner">The connection that handles the messages.</param>
		public RoundTripCountingConnection(IConnection inner)
		{
			this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
		}

		/// <summary>
		/// Gets the number of round-trips since the creation or the last <see cref="Reset"/>.
		/// </summary>
		public int RoundTrips => Volatile.Read(ref roundTrips);

		/// <summary>
		/// Gets the number of messages since the creation or the last <see cref="Reset"/>.
		/// </summary>
		public int Messages => Volatile.Read(ref messages);

		/// <summary>
		/// Gets or sets the latency of one round-trip, used by <see cref="EstimatedDuration"/> and by <see cref="DelayRoundTrips"/>.
		/// </summary>
		public TimeSpan LatencyPerRoundTrip { get; set; }

		/// <summary>
		/// Gets or sets a value indicating whether every round-trip waits <see cref="LatencyPerRoundTrip"/> before it is
		/// handled, to experience the latency of a remote system instead of only estimating it.
		/// </summary>
		public bool DelayRoundTrips { get; set; }

		/// <summary>
		/// Gets the time the counted round-trips take at <see cref="LatencyPerRoundTrip"/> when they are sent one after
		/// the other, which is how most operations send them.
		/// </summary>
		public TimeSpan EstimatedDuration => TimeSpan.FromTicks(LatencyPerRoundTrip.Ticks * RoundTrips);

		/// <inheritdoc/>
		public string UserDomainName => inner.UserDomainName;

		/// <inheritdoc/>
		public Guid ConnectionID => inner.ConnectionID;

		/// <inheritdoc/>
		public bool IsShuttingDown => inner.IsShuttingDown;

		/// <inheritdoc/>
		public IAsyncMessageHandler Async => inner.Async;

		/// <inheritdoc/>
		public bool IsReceiving => inner.IsReceiving;

		/// <inheritdoc/>
		public ServerDetails ServerDetails => inner.ServerDetails;

		/// <summary>
		/// Gets the number of messages per kind, for example <c>DOM read (Resource Studio/Configuration)</c>.
		/// </summary>
		/// <returns>The number of messages per kind, ordered from the most frequent kind.</returns>
		public IReadOnlyList<KeyValuePair<string, int>> GetMessagesByKind()
		{
			return messagesByKind
				.OrderByDescending(x => x.Value)
				.ThenBy(x => x.Key, StringComparer.Ordinal)
				.ToList();
		}

		/// <summary>
		/// Clears the counters.
		/// </summary>
		public void Reset()
		{
			Interlocked.Exchange(ref roundTrips, 0);
			Interlocked.Exchange(ref messages, 0);
			messagesByKind.Clear();
		}

		/// <summary>
		/// Clears the counters, runs the action and returns the round-trips it made.
		/// </summary>
		/// <param name="action">The operation to measure.</param>
		/// <returns>The round-trips of the operation.</returns>
		public RoundTripMeasurement Measure(Action action)
		{
			if (action == null)
			{
				throw new ArgumentNullException(nameof(action));
			}

			Reset();
			action();
			return new RoundTripMeasurement(RoundTrips, Messages, EstimatedDuration, GetMessagesByKind());
		}

		/// <inheritdoc/>
		public DMSMessage[] HandleMessage(DMSMessage msg)
		{
			Count(new[] { msg });
			return inner.HandleMessage(msg);
		}

		/// <inheritdoc/>
		public DMSMessage[] HandleMessages(DMSMessage[] msgs)
		{
			Count(msgs);
			return inner.HandleMessages(msgs);
		}

		/// <inheritdoc/>
		public DMSMessage HandleSingleResponseMessage(DMSMessage msg)
		{
			Count(new[] { msg });
			return inner.HandleSingleResponseMessage(msg);
		}

		/// <inheritdoc/>
		public event ConnectionClosedHandler OnClose
		{
			add => inner.OnClose += value;
			remove => inner.OnClose -= value;
		}

		/// <inheritdoc/>
		public event NewMessageEventHandler OnNewMessage
		{
			add => inner.OnNewMessage += value;
			remove => inner.OnNewMessage -= value;
		}

		/// <inheritdoc/>
		public event AbnormalCloseEventHandler OnAbnormalClose
		{
			add => inner.OnAbnormalClose += value;
			remove => inner.OnAbnormalClose -= value;
		}

		/// <inheritdoc/>
		public event EventsDroppedEventHandler OnEventsDropped
		{
			add => inner.OnEventsDropped += value;
			remove => inner.OnEventsDropped -= value;
		}

		/// <inheritdoc/>
		public event SubscriptionCompleteEventHandler OnSubscriptionComplete
		{
			add => inner.OnSubscriptionComplete += value;
			remove => inner.OnSubscriptionComplete -= value;
		}

		/// <inheritdoc/>
		public event AuthenticationChallengeEventHandler OnAuthenticationChallenge
		{
			add => inner.OnAuthenticationChallenge += value;
			remove => inner.OnAuthenticationChallenge -= value;
		}

		/// <inheritdoc/>
		public event EventHandler<SubscriptionStateEventArgs> OnSubscriptionState
		{
			add => inner.OnSubscriptionState += value;
			remove => inner.OnSubscriptionState -= value;
		}

		/// <inheritdoc/>
		public CreateSubscriptionResponseMessage Subscribe(params SubscriptionFilter[] filters) => inner.Subscribe(filters);

		/// <inheritdoc/>
		public void Unsubscribe() => inner.Unsubscribe();

		/// <inheritdoc/>
		public void AddSubscription(string setID, params SubscriptionFilter[] newFilters) => inner.AddSubscription(setID, newFilters);

		/// <inheritdoc/>
		public void RemoveSubscription(string setID, params SubscriptionFilter[] deletedFilters) => inner.RemoveSubscription(setID, deletedFilters);

		/// <inheritdoc/>
		public void ReplaceSubscription(string setID, params SubscriptionFilter[] newFilters) => inner.ReplaceSubscription(setID, newFilters);

		/// <inheritdoc/>
		public void ClearSubscriptions(string setID) => inner.ClearSubscriptions(setID);

		/// <inheritdoc/>
		public ITrackedSubscriptionUpdate TrackSubscribe(params SubscriptionFilter[] filters) => inner.TrackSubscribe(filters);

		/// <inheritdoc/>
		public ITrackedSubscriptionUpdate TrackAddSubscription(string setID, params SubscriptionFilter[] newFilters) => inner.TrackAddSubscription(setID, newFilters);

		/// <inheritdoc/>
		public ITrackedSubscriptionUpdate TrackRemoveSubscription(string setID, params SubscriptionFilter[] deletedFilters) => inner.TrackRemoveSubscription(setID, deletedFilters);

		/// <inheritdoc/>
		public ITrackedSubscriptionUpdate TrackReplaceSubscription(string setID, params SubscriptionFilter[] newFilters) => inner.TrackReplaceSubscription(setID, newFilters);

		/// <inheritdoc/>
		public ITrackedSubscriptionUpdate TrackClearSubscriptions(string setID) => inner.TrackClearSubscriptions(setID);

		/// <inheritdoc/>
		public ITrackedSubscriptionUpdate TrackUpdateSubscription(UpdateSubscriptionMultiMessage multi) => inner.TrackUpdateSubscription(multi);

		/// <inheritdoc/>
		public bool SupportsFeature(CompatibilityFlags flags) => inner.SupportsFeature(flags);

		/// <inheritdoc/>
		public bool SupportsFeature(string name) => inner.SupportsFeature(name);

		/// <inheritdoc/>
		public GetElementProtocolResponseMessage GetElementProtocol(int dmaid, int eid) => inner.GetElementProtocol(dmaid, eid);

		/// <inheritdoc/>
		public GetProtocolInfoResponseMessage GetProtocol(string name, string version) => inner.GetProtocol(name, version);

		/// <inheritdoc/>
		public void FireOnAsyncResponse(AsyncResponseEvent responseEvent, ref bool handled) => inner.FireOnAsyncResponse(responseEvent, ref handled);

		/// <inheritdoc/>
		public DMSMessage[] UnPack(DMSMessage[] messages) => inner.UnPack(messages);

		/// <inheritdoc/>
		public void SafeWait(int timeout) => inner.SafeWait(timeout);

		/// <inheritdoc/>
		public void Dispose() => inner.Dispose();

		private static string Describe(DMSMessage message)
		{
			switch (message)
			{
				case null:
					return "null";

				case ManagerStoreReadRequest<DomInstance> read:
					return $"DOM read ({DescribeDomFilter(read.Query?.Filter?.ToString())})";

				case ManagerStoreStartPagingRequest<DomInstance> paging:
					return $"DOM read, first page ({DescribeDomFilter(paging.Filter?.Filter?.ToString())})";

				case ManagerStoreCountRequest<DomInstance> count:
					return $"DOM count ({DescribeDomFilter(count.Query?.Filter?.ToString())})";

				default:
					return FriendlyName(message.GetType());
			}
		}

		// The filter text contains the IDs of the DOM definitions it is restricted to.
		private static string DescribeDomFilter(string filter)
		{
			if (String.IsNullOrEmpty(filter))
			{
				return "no filter";
			}

			var names = DomDefinitionNames.Value
				.Where(x => filter.IndexOf(x.Key, StringComparison.OrdinalIgnoreCase) >= 0)
				.Select(x => x.Value)
				.OrderBy(x => x, StringComparer.Ordinal)
				.ToList();

			return names.Count == 0 ? "unknown definition" : String.Join(", ", names);
		}

		private static string FriendlyName(Type type)
		{
			if (!type.IsGenericType)
			{
				return type.Name;
			}

			var name = type.Name.Substring(0, type.Name.IndexOf('`'));
			return $"{name}<{String.Join(", ", type.GetGenericArguments().Select(FriendlyName))}>";
		}

		// Collects the DOM definitions of the MediaOps Plan modules from the generated IDs classes, such as
		// SlcResource_StudioIds.Definitions.Resourcepool, so a read is labeled "Resource Studio/Resourcepool".
		private static IReadOnlyDictionary<string, string> ReadDomDefinitionNames()
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			var idsTypes = typeof(Plan.API.IMediaOpsPlanApi).Assembly.GetTypes()
				.Where(x => x.IsClass && x.Name.StartsWith("Slc", StringComparison.Ordinal) && x.Name.EndsWith("Ids", StringComparison.Ordinal));

			foreach (var idsType in idsTypes)
			{
				var definitions = idsType.GetNestedType("Definitions", BindingFlags.Public | BindingFlags.NonPublic);
				if (definitions == null)
				{
					continue;
				}

				var module = idsType.Name.Substring(3, idsType.Name.Length - 6).Replace('_', ' ');
				foreach (var property in definitions.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Where(x => x.PropertyType == typeof(DomDefinitionId)))
				{
					var id = (DomDefinitionId)property.GetValue(null);
					names[id.Id.ToString()] = $"{module}/{property.Name}";
				}
			}

			return names;
		}

		private void Count(DMSMessage[] msgs)
		{
			Interlocked.Increment(ref roundTrips);

			foreach (var message in msgs ?? Array.Empty<DMSMessage>())
			{
				Interlocked.Increment(ref messages);
				messagesByKind.AddOrUpdate(Describe(message), 1, (_, count) => count + 1);
			}

			if (DelayRoundTrips && LatencyPerRoundTrip > TimeSpan.Zero)
			{
				Thread.Sleep(LatencyPerRoundTrip);
			}
		}
	}
}
