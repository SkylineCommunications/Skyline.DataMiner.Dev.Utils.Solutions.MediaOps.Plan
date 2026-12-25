namespace RT_MediaOps.Plan.Simulation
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
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.SubscriptionFilters;

	using Parameter = Skyline.DataMiner.Net.Profiles.Parameter;
	using WorkflowDefinitions = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Definitions;
	using PropertiesDefinitions = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcProperties.SlcPropertiesIds.Definitions;
	using ResourceStudioDefinitions = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Definitions;

	/// <summary>
	/// Wraps a connection and counts the reads of orchestration settings (configuration DOM instances), profile
	/// parameters, jobs, recurring jobs, workflows, resource pools, resources and properties that pass through it, so tests can verify when these are read.
	/// </summary>
	internal sealed class CountingConnection : IConnection
	{
		private static readonly string WorkflowConfigurationDefinitionId = WorkflowDefinitions.Configuration.Id.ToString();
		private static readonly string ResourceStudioConfigurationDefinitionId = ResourceStudioDefinitions.Configuration.Id.ToString();

		private static readonly string JobDefinitionId = WorkflowDefinitions.Jobs.Id.ToString();
		private static readonly string RecurringJobDefinitionId = WorkflowDefinitions.RecurringJobs.Id.ToString();
		private static readonly string WorkflowDefinitionId = WorkflowDefinitions.Workflows.Id.ToString();
		private static readonly string ResourcePoolDefinitionId = ResourceStudioDefinitions.Resourcepool.Id.ToString();
		private static readonly string ResourceDefinitionId = ResourceStudioDefinitions.Resource.Id.ToString();
		private static readonly string PropertyDefinitionId = PropertiesDefinitions.Property.Id.ToString();
		private static readonly string PropertyValuesDefinitionId = PropertiesDefinitions.PropertyValues.Id.ToString();

		private readonly IConnection inner;
		private readonly ConcurrentQueue<string> recurringJobReadFilters = new ConcurrentQueue<string>();
		private int configurationReads;
		private int profileParameterReads;
		private int jobReads;
		private int workflowReads;
		private int resourcePoolReads;
		private int resourceReads;
		private int propertyReads;
		private int propertyValuesReads;
		private int elementReads;
		private int maxPropertyReadClauses;
		private int rejectedDomInstanceWrites;

		internal CountingConnection(IConnection inner)
		{
			this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
		}

		/// <summary>
		/// Gets the number of reads of workflow or resource studio configuration DOM instances.
		/// </summary>
		internal int ConfigurationReads => Volatile.Read(ref configurationReads);

		/// <summary>
		/// Gets the number of profile parameter reads.
		/// </summary>
		internal int ProfileParameterReads => Volatile.Read(ref profileParameterReads);

		/// <summary>
		/// Gets the number of reads of job DOM instances.
		/// </summary>
		internal int JobReads => Volatile.Read(ref jobReads);

		/// <summary>
		/// Gets the filters of the reads of recurring job DOM instances.
		/// </summary>
		internal IReadOnlyList<string> RecurringJobReadFilters => recurringJobReadFilters.ToList();

		/// <summary>
		/// Gets the number of reads of workflow DOM instances.
		/// </summary>
		internal int WorkflowReads => Volatile.Read(ref workflowReads);

		/// <summary>
		/// Gets the number of reads of resource pool DOM instances.
		/// </summary>
		internal int ResourcePoolReads => Volatile.Read(ref resourcePoolReads);

		/// <summary>
		/// Gets the number of reads of resource DOM instances, both partial and full.
		/// </summary>
		internal int ResourceReads => Volatile.Read(ref resourceReads);

		/// <summary>
		/// Gets the number of reads of property definition DOM instances.
		/// </summary>
		internal int PropertyReads => Volatile.Read(ref propertyReads);

		/// <summary>
		/// Gets the largest number of clauses in the filter of a read of property definition DOM instances.
		/// </summary>
		internal int MaxPropertyReadClauses => Volatile.Read(ref maxPropertyReadClauses);

		/// <summary>
		/// Gets the number of reads of property value DOM instances.
		/// </summary>
		internal int PropertyValuesReads => Volatile.Read(ref propertyValuesReads);

		/// <summary>
		/// Gets the number of element reads by ID.
		/// </summary>
		internal int ElementReads => Volatile.Read(ref elementReads);

		/// <summary>
		/// Gets or sets a value indicating whether the next configuration read fails, like a read that times out.
		/// </summary>
		internal bool FailNextConfigurationRead { get; set; }

		internal Func<DMSMessage, bool> FailNextMessageWhen { get; set; }

		/// <summary>
		/// Gets or sets the exception that <see cref="FailNextMessageWhen"/> throws instead of a <see cref="TimeoutException"/>.
		/// </summary>
		internal Exception? FailureException { get; set; }

		internal bool FailureTriggered { get; private set; }

		/// <summary>
		/// Gets or sets which DOM instances a bulk create or update leaves out, so they are reported as not saved while
		/// the other instances of the same request are saved.
		/// </summary>
		internal Func<DomInstance, bool>? RejectDomInstanceWrite { get; set; }

		/// <summary>
		/// Gets or sets the reason of the DOM error that is reported for a rejected instance, for example
		/// <see cref="DomInstanceError.Reason.StatusChangeNotAllowedForNormalUpdate"/> to mirror a concurrent status transition.
		/// </summary>
		internal DomInstanceError.Reason? RejectionReason { get; set; }

		internal int RejectedDomInstanceWrites => Volatile.Read(ref rejectedDomInstanceWrites);

		internal void Reset()
		{
			Interlocked.Exchange(ref configurationReads, 0);
			Interlocked.Exchange(ref profileParameterReads, 0);
			Interlocked.Exchange(ref jobReads, 0);
			Interlocked.Exchange(ref workflowReads, 0);
			Interlocked.Exchange(ref resourcePoolReads, 0);
			Interlocked.Exchange(ref resourceReads, 0);
			Interlocked.Exchange(ref propertyReads, 0);
			Interlocked.Exchange(ref propertyValuesReads, 0);
			Interlocked.Exchange(ref elementReads, 0);
			Interlocked.Exchange(ref maxPropertyReadClauses, 0);

			while (recurringJobReadFilters.TryDequeue(out _))
			{
			}
		}

		private void Count(DMSMessage message)
		{
			CountDomRead(message);

			if (FailNextMessageWhen != null && FailNextMessageWhen(message))
			{
				FailNextMessageWhen = null;
				FailureTriggered = true;
				throw FailureException ?? new TimeoutException("Simulated failure of a selected message.");
			}


			switch (message)
			{
				case ManagerStoreReadRequest<DomInstance> read when IsConfigurationFilter(read.Query?.Filter?.ToString()):
					Interlocked.Increment(ref configurationReads);
					ThrowIfConfigurationReadMustFail();
					break;

				case ManagerStoreStartPagingRequest<DomInstance> paging when IsConfigurationFilter(paging.Filter?.ToString()):
					Interlocked.Increment(ref configurationReads);
					ThrowIfConfigurationReadMustFail();
					break;

				case ManagerStoreReadRequest<Parameter> _:
				case ManagerStoreStartPagingRequest<Parameter> _:
					Interlocked.Increment(ref profileParameterReads);
					break;

				case GetElementByIDMessage _:
					Interlocked.Increment(ref elementReads);
					break;
			}
		}

		private void CountDomRead(DMSMessage message)
		{
			FilterElement<DomInstance>? filterElement;
			switch (message)
			{
				case ManagerStoreReadRequest<DomInstance> read:
					filterElement = read.Query?.Filter;
					break;

				case ManagerStoreStartPagingRequest<DomInstance> paging:
					filterElement = paging.Filter?.Filter;
					break;

				default:
					return;
			}

			var filter = filterElement?.ToString();

			if (Contains(filter, JobDefinitionId))
			{
				Interlocked.Increment(ref jobReads);
			}

			if (Contains(filter, RecurringJobDefinitionId))
			{
				recurringJobReadFilters.Enqueue(filter!);
			}

			if (Contains(filter, WorkflowDefinitionId))
			{
				Interlocked.Increment(ref workflowReads);
			}

			if (Contains(filter, ResourcePoolDefinitionId))
			{
				Interlocked.Increment(ref resourcePoolReads);
			}

			if (Contains(filter, ResourceDefinitionId))
			{
				Interlocked.Increment(ref resourceReads);
			}

			if (Contains(filter, PropertyDefinitionId))
			{
				Interlocked.Increment(ref propertyReads);
				UpdateMax(ref maxPropertyReadClauses, CountClauses(filterElement));
			}

			if (Contains(filter, PropertyValuesDefinitionId))
			{
				Interlocked.Increment(ref propertyValuesReads);
			}
		}

		private static int CountClauses(FilterElement<DomInstance>? filter)
		{
			switch (filter)
			{
				case ANDFilterElement<DomInstance> and: return and.subFilters.Sum(CountClauses);
				case ORFilterElement<DomInstance> or: return or.subFilters.Sum(CountClauses);
				case null: return 0;
				default: return 1;
			}
		}

		private static void UpdateMax(ref int location, int value)
		{
			int current;
			while (value > (current = Volatile.Read(ref location)) && Interlocked.CompareExchange(ref location, value, current) != current)
			{
			}
		}

		// Sends the request without the rejected instances and reports them as unsuccessful in the bulk result of the
		// response, like DOM does for an instance it refuses to save.
		private DMSMessage[] Send(DMSMessage[]? messages, Func<DMSMessage[], DMSMessage[]> send)
		{
			var reject = RejectDomInstanceWrite;
			if (reject == null || messages == null)
			{
				return send(messages!);
			}

			var rejectedIds = new List<DomInstanceId>();
			var toSend = messages.Select(message =>
			{
				if (!(message is ManagerStoreBulkCreateOrUpdateRequest<DomInstance> bulkWrite) || bulkWrite.Objects == null || !bulkWrite.Objects.Any(reject))
				{
					return message;
				}

				rejectedIds.AddRange(bulkWrite.Objects.Where(reject).Select(x => x.ID));

				return new ManagerStoreBulkCreateOrUpdateRequest<DomInstance>(bulkWrite.Objects.Where(x => !reject(x)).ToList(), bulkWrite.OperationMeta)
				{
					ModuleId = bulkWrite.ModuleId,
					ExtraTypeIdentifier = bulkWrite.ExtraTypeIdentifier,
					TraceInfo = bulkWrite.TraceInfo,
				};
			}).ToArray();

			var responses = send(toSend);
			if (rejectedIds.Count == 0)
			{
				return responses;
			}

			Interlocked.Add(ref rejectedDomInstanceWrites, rejectedIds.Count);

			return responses.Select(response =>
			{
				if (!(response is ManagerStoreCrudResponse<DomInstance> crudResponse))
				{
					return response;
				}

				var traceDataPerItem = new Dictionary<DomInstanceId, TraceData>();
				foreach (var id in rejectedIds)
				{
					var traceData = new TraceData();
					var error = new DomInstanceError { DomInstanceId = id, Message = "Simulated rejection of the DOM instance." };
					if (RejectionReason.HasValue)
					{
						error.ErrorReason = RejectionReason.Value;
					}

					traceData.Add(error);
					traceDataPerItem[id] = traceData;
				}

				// The bulk result is carried as custom response data, which has no public getter.
				var savedResult = typeof(ManagerStoreCrudResponse<DomInstance>)
					.GetProperty("_customResponseData", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)?
					.GetValue(crudResponse) as BulkCreateOrUpdateResult<DomInstance, DomInstanceId>
					?? throw new InvalidOperationException("The bulk write response holds no bulk result.");
				var result = new BulkCreateOrUpdateResult<DomInstance, DomInstanceId>(savedResult.SuccessfulItems, rejectedIds, traceDataPerItem);

				return new ManagerStoreCrudResponse<DomInstance>((object)result)
				{
					Objects = crudResponse.Objects,
					TraceData = crudResponse.TraceData,
				};
			}).ToArray();
		}

		private static bool Contains(string? filter, string definitionId)
		{
			return filter != null && filter.IndexOf(definitionId, StringComparison.OrdinalIgnoreCase) >= 0;
		}

		private void ThrowIfConfigurationReadMustFail()
		{
			if (FailNextConfigurationRead)
			{
				FailNextConfigurationRead = false;
				throw new TimeoutException("Simulated failure of a configuration read.");
			}
		}

		private static bool IsConfigurationFilter(string? filter)
		{
			return filter != null
				&& (filter.IndexOf(WorkflowConfigurationDefinitionId, StringComparison.OrdinalIgnoreCase) >= 0
					|| filter.IndexOf(ResourceStudioConfigurationDefinitionId, StringComparison.OrdinalIgnoreCase) >= 0);
		}

		#region IConnection implementation

		public string UserDomainName => inner.UserDomainName;

		public Guid ConnectionID => inner.ConnectionID;

		public bool IsShuttingDown => inner.IsShuttingDown;

		public IAsyncMessageHandler Async => inner.Async;

		public bool IsReceiving => inner.IsReceiving;

		public ServerDetails ServerDetails => inner.ServerDetails;

		public event ConnectionClosedHandler OnClose
		{
			add => inner.OnClose += value;
			remove => inner.OnClose -= value;
		}

		public event NewMessageEventHandler OnNewMessage
		{
			add => inner.OnNewMessage += value;
			remove => inner.OnNewMessage -= value;
		}

		public event AbnormalCloseEventHandler OnAbnormalClose
		{
			add => inner.OnAbnormalClose += value;
			remove => inner.OnAbnormalClose -= value;
		}

		public event EventsDroppedEventHandler OnEventsDropped
		{
			add => inner.OnEventsDropped += value;
			remove => inner.OnEventsDropped -= value;
		}

		public event SubscriptionCompleteEventHandler OnSubscriptionComplete
		{
			add => inner.OnSubscriptionComplete += value;
			remove => inner.OnSubscriptionComplete -= value;
		}

		public event AuthenticationChallengeEventHandler OnAuthenticationChallenge
		{
			add => inner.OnAuthenticationChallenge += value;
			remove => inner.OnAuthenticationChallenge -= value;
		}

		public event EventHandler<SubscriptionStateEventArgs> OnSubscriptionState
		{
			add => inner.OnSubscriptionState += value;
			remove => inner.OnSubscriptionState -= value;
		}

		public DMSMessage[] HandleMessage(DMSMessage msg)
		{
			Count(msg);
			return Send(new[] { msg }, x => inner.HandleMessage(x.Single()));
		}

		public DMSMessage[] HandleMessages(DMSMessage[] msgs)
		{
			foreach (var msg in msgs ?? Array.Empty<DMSMessage>())
			{
				Count(msg);
			}

			return Send(msgs, inner.HandleMessages);
		}

		public DMSMessage HandleSingleResponseMessage(DMSMessage msg)
		{
			Count(msg);
			return Send(new[] { msg }, x => new[] { inner.HandleSingleResponseMessage(x.Single()) }).Single();
		}

		public CreateSubscriptionResponseMessage Subscribe(params SubscriptionFilter[] filters) => inner.Subscribe(filters);

		public void Unsubscribe() => inner.Unsubscribe();

		public void AddSubscription(string setID, params SubscriptionFilter[] newFilters) => inner.AddSubscription(setID, newFilters);

		public void RemoveSubscription(string setID, params SubscriptionFilter[] deletedFilters) => inner.RemoveSubscription(setID, deletedFilters);

		public void ReplaceSubscription(string setID, params SubscriptionFilter[] newFilters) => inner.ReplaceSubscription(setID, newFilters);

		public void ClearSubscriptions(string setID) => inner.ClearSubscriptions(setID);

		public ITrackedSubscriptionUpdate TrackSubscribe(params SubscriptionFilter[] filters) => inner.TrackSubscribe(filters);

		public ITrackedSubscriptionUpdate TrackAddSubscription(string setID, params SubscriptionFilter[] newFilters) => inner.TrackAddSubscription(setID, newFilters);

		public ITrackedSubscriptionUpdate TrackRemoveSubscription(string setID, params SubscriptionFilter[] deletedFilters) => inner.TrackRemoveSubscription(setID, deletedFilters);

		public ITrackedSubscriptionUpdate TrackReplaceSubscription(string setID, params SubscriptionFilter[] newFilters) => inner.TrackReplaceSubscription(setID, newFilters);

		public ITrackedSubscriptionUpdate TrackClearSubscriptions(string setID) => inner.TrackClearSubscriptions(setID);

		public ITrackedSubscriptionUpdate TrackUpdateSubscription(UpdateSubscriptionMultiMessage multi) => inner.TrackUpdateSubscription(multi);

		public bool SupportsFeature(CompatibilityFlags flags) => inner.SupportsFeature(flags);

		public bool SupportsFeature(string name) => inner.SupportsFeature(name);

		public GetElementProtocolResponseMessage GetElementProtocol(int dmaid, int eid) => inner.GetElementProtocol(dmaid, eid);

		public GetProtocolInfoResponseMessage GetProtocol(string name, string version) => inner.GetProtocol(name, version);

		public void FireOnAsyncResponse(AsyncResponseEvent responseEvent, ref bool handled) => inner.FireOnAsyncResponse(responseEvent, ref handled);

		public DMSMessage[] UnPack(DMSMessage[] messages) => inner.UnPack(messages);

		public void SafeWait(int timeout) => inner.SafeWait(timeout);

		public void Dispose() => inner.Dispose();

		#endregion
	}
}
