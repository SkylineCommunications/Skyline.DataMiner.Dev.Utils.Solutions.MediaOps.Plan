namespace RT_MediaOps.Plan.RegressionTests
{
	using System.Linq;

	using Skyline.DataMiner.Core.DataMinerSystem.Common;
	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.Profiles;
	using Skyline.DataMiner.Solutions.Categories.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	public sealed class IntegrationTestContext : IDisposable
	{
		private readonly object connectionLock = new object();
		private readonly Config config;

		private readonly System.Threading.AsyncLocal<ConnectionHelpers> helpers = new System.Threading.AsyncLocal<ConnectionHelpers>();

		private IConnection connection;
		private volatile int connectionGeneration;

		public IntegrationTestContext()
		{
			config = Config.Load();
			Initialize();
		}

		private void Initialize()
		{
			var newConnection = config.UseRealDma
				? CreateRealConnection(config)
				: CreateSimulatedConnection();

			try
			{
				var api = new ConnectionHelpers(newConnection, connectionGeneration + 1, Logger).Api;
				_ = api.Capabilities.SystemCapabilities.ResourceType;
			}
			catch
			{
				newConnection.Dispose();
				throw;
			}

			connection = newConnection;
			connectionGeneration++;
		}

		/// <summary>
		/// Verifies that the underlying connection is still usable and recreates it when needed.
		/// A real DataMiner Agent connection can be shut down or lose its authentication during a
		/// long-running test session; when that happens a fresh connection is created and all
		/// connection-bound helpers are re-initialized. The simulated connection holds the in-memory
		/// system state, so it is never recreated.
		/// </summary>
		public void EnsureConnected()
		{
			lock (connectionLock)
			{
				if (!IsConnectionHealthy())
				{
					connection.Dispose();
					Initialize();
				}
			}

			// Create the helpers on the calling test's context, so the tasks it starts later inherit them.
			_ = Helpers;
		}

		private bool IsConnectionHealthy()
		{
			// The simulated connection holds the in-memory system state, never shuts down and has no
			// authentication, so it must never be recreated.
			if (!config.UseRealDma)
			{
				return true;
			}

			return connection is Skyline.DataMiner.Net.Connection realConnection
				&& !realConnection.IsShuttingDown
				&& realConnection.IsAuthenticated;
		}

		private IConnection CreateRealConnection(Config config)
		{
			Logger.Information($"Connecting to DataMiner at {config.BaseUrl} as {config.Username} in domain {config.Domain}...");

			var connection = Skyline.DataMiner.Net.ConnectionSettings.GetConnection(config.BaseUrl)
				?? throw new NullReferenceException("Unable to connect to DataMiner");

			connection.OnClose += (reason) => Logger.Information($"Connection closed: {reason}");
			connection.OnAbnormalClose += (s, e) => Logger.Warning($"Connection closed abnormally: {e.Reason}");
			connection.OnForcedLogout += (s, e) => Logger.Warning($"Connection forced logout: {e.Reason}");

			connection.ConnectTimeoutTime = 60000;
			connection.PollingRequestTimeout = 60000;
			connection.ConnectionCheckingInterval = 120000;
			connection.ConnectionCheckFailMax = 5;

			connection.Authenticate(config.Username, config.Password, config.Domain);
			connection.Subscribe();

			return connection;
		}

		private static IConnection CreateSimulatedConnection()
		{
			var dms = MediaOpsPlanSimulation.Create();
			return dms.CreateConnection();
		}


		/// <summary>
		/// Gets a value indicating whether the tests run against a real DataMiner Agent. The simulated connection only
		/// implements part of the DataMiner functionality, so tests that rely on functionality it does not implement
		/// must be skipped when this is <see langword="false"/>.
		/// </summary>
		public bool UseRealDma => config.UseRealDma;

		/// <summary>
		/// Gets a value indicating whether SRM ignores canceled reservations when it checks whether a resource update,
		/// such as a changed availability window, would move reservations to quarantine. This was fixed in DataMiner
		/// 10.7.1; the simulated connection behaves like the fixed version.
		/// </summary>
		internal bool IgnoresCanceledReservationsOnResourceUpdate => !UseRealDma || !Dms.GetAgents().First().IsVersionHigher("10.7.1.0");

		public IMediaOpsPlanApi Api => Helpers.Api;

		public IDms Dms => Helpers.Dms;

		public ConsolePlanLogger Logger { get; private set; } = new ConsolePlanLogger();

		public DomHelper ResourceStudioDomHelper => Helpers.ResourceStudioDomHelper;

		public ResourceManagerHelper ResourceManagerHelper => Helpers.ResourceManagerHelper;

		public ProfileHelper ProfileHelper => Helpers.ProfileHelper;

		public ICategoriesApi CategoriesApi => Helpers.CategoriesApi;

		public ProtocolFunctionHelper ProtocolFunctionHelper => Helpers.ProtocolFunctionHelper;

		private ConnectionHelpers Helpers
		{
			get
			{
				var current = helpers.Value;
				if (current == null || current.Generation != connectionGeneration)
				{
					lock (connectionLock)
					{
						current = new ConnectionHelpers(connection, connectionGeneration, Logger);
					}

					helpers.Value = current;
				}

				return current;
			}
		}

		/// <summary>
		/// Creates a <see cref="Skyline.DataMiner.Net.ResourceManagerHelper"/> that is not shared with other tests.
		/// Use it when a test inspects <c>GetTraceDataLastCall()</c>, which reports the last call made through that
		/// helper and would otherwise be overwritten by tests running in parallel.
		/// </summary>
		internal ResourceManagerHelper CreateResourceManagerHelper()
		{
			lock (connectionLock)
			{
				return new ResourceManagerHelper(connection.HandleSingleResponseMessage);
			}
		}

		/// <summary>
		/// Reports the quarantine of the reservation on the job, as the MediaOps_SRM_QuarantineHandling script does, and
		/// returns the stored job. On a real agent that script updates the job itself, so it is awaited first to avoid
		/// modifying a copy of the job that the script makes outdated.
		/// </summary>
		internal Job ReportQuarantineOnJob(Guid jobId)
		{
			if (UseRealDma)
			{
				// The script needs 3-15 s on an idle agent; allow for the extra load of tests running in parallel.
				var timeout = DateTime.UtcNow.AddSeconds(60);
				while (!Api.Jobs.Read(jobId).Errors.Any(x => x.Code == QuarantinedReservationJobValidationError.ErrorCode))
				{
					if (DateTime.UtcNow > timeout)
					{
						throw new TimeoutException($"The quarantine handling script did not report the quarantine on job {jobId}.");
					}

					System.Threading.Thread.Sleep(500);
				}
			}

			var job = Api.Jobs.Read(jobId);
			return Api.Jobs.Validate([job]).Single().SyncToJob() ? Api.Jobs.Update(job) : job;
		}

		/// <summary>
		/// Reads the current job settings DOM instance and captures it as a <see cref="JobSettingsSnapshot"/>
		/// that can later be passed to <see cref="RestoreJobSettings"/>.
		/// </summary>
		internal JobSettingsSnapshot CreateJobSettingsSnapshot()
		{
			var instance = GetJobSettingsInstance();
			return JobSettingsSnapshot.FromDom(instance);
		}

		/// <summary>
		/// Restores the job settings DOM instance to the values captured in the given <paramref name="snapshot"/>.
		/// Writes directly to the DOM so all properties (including those not exposed by the public API,
		/// such as <c>JobIDNextSequence</c>) are restored.
		/// </summary>
		internal void RestoreJobSettings(JobSettingsSnapshot snapshot)
		{
			if (snapshot == null)
			{
				throw new ArgumentNullException(nameof(snapshot));
			}

			var planApi = (MediaOpsPlanApi)Api;
			var instance = GetJobSettingsInstance();
			snapshot.ApplyTo(instance);
			planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.Update(instance.ToInstance());
		}

		private AppSettingsInstance GetJobSettingsInstance()
		{
			var planApi = (MediaOpsPlanApi)Api;
			var instance = planApi.DomHelpers.SlcWorkflowHelper
				.GetAppSettings(DomInstanceExposers.Id.Equal(DomJobSettingHandler.JobSettingId))
				.SingleOrDefault()
				?? throw new InvalidOperationException("Job settings DOM instance not found.");
			return instance;
		}

		public void Dispose()
		{
			connection.Dispose();
		}

		private sealed class ConnectionHelpers
		{
			public ConnectionHelpers(IConnection connection, int generation, ConsolePlanLogger logger)
			{
				Generation = generation;

				Api = connection.GetMediaOpsPlanApi() ?? throw new NullReferenceException("Unable to create MediaOpsPlanApi");
				Dms = connection.GetDms() ?? throw new NullReferenceException("Unable to get DMS");

				Api.SetLogger(logger);
				ResourceStudioDomHelper = new DomHelper(connection.HandleMessages, "(slc)resource_studio") ?? throw new NullReferenceException("Unable to create ResourceStudioDomHelper");

				ResourceManagerHelper = new ResourceManagerHelper(connection.HandleSingleResponseMessage) ?? throw new NullReferenceException("Unable to create ResourceManagerHelper");
				ProfileHelper = new ProfileHelper(connection.HandleMessages) ?? throw new NullReferenceException("Unable to create ProfileHelper");
				CategoriesApi = connection.GetCategoriesApi() ?? throw new NullReferenceException("Unable to create CategoriesApi");
				CategoriesApi.SetLogger(new ConsoleCategoriesLogger());
				ProtocolFunctionHelper = new ProtocolFunctionHelper(connection.HandleMessages) ?? throw new NullReferenceException("Unable to create ProtocolFunctionHelper");
			}

			public int Generation { get; }

			public IMediaOpsPlanApi Api { get; }

			public IDms Dms { get; }

			public DomHelper ResourceStudioDomHelper { get; }

			public ResourceManagerHelper ResourceManagerHelper { get; }

			public ProfileHelper ProfileHelper { get; }

			public ICategoriesApi CategoriesApi { get; }

			public ProtocolFunctionHelper ProtocolFunctionHelper { get; }
		}
	}
}
