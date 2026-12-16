namespace Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation
{
	using System;
	using System.Collections;
	using System.Collections.Concurrent;
	using System.Collections.Generic;
	using System.Linq;
	using System.Threading;

	using Newtonsoft.Json;

	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.AppPackages;
	using Skyline.DataMiner.Net.AppPackages.Messages;
	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Automation;
	using Skyline.DataMiner.Net.Automation.CustomEntryPoint;
	using Skyline.DataMiner.Net.ManagerStore;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.Advanced;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Inputs;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Connection;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Querying;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Stores;
	using Skyline.DataMiner.Utils.DOM.UnitTesting;

	/// <summary>
	/// Central in-memory dispatcher that replies to SLNet messages in the same way a real
	/// DataMiner Agent would. Used to provide an <see cref="IConnection"/> for unit and
	/// integration testing without a live DataMiner System.
	/// </summary>
	public sealed class SimulatedDms
	{
		// Keys of the MediaOps Live script info protocol, which MediaOps Live keeps internal.
		private const string ScriptActionKey = "OrchestrationScriptAction";
		private const string ScriptInfoAction = "OrchestrationScriptInfo";
		private const string ScriptInputKey = "OrchestrationScriptInput";
		private const string ScriptInfoOutputKey = "OrchestrationScriptInfo";

		private readonly ConcurrentBag<SimulatedConnection> _connections = new ConcurrentBag<SimulatedConnection>();
		private readonly ConcurrentBag<InstalledAppInfo> _appPackages = new ConcurrentBag<InstalledAppInfo>();
		private readonly List<SimulatedElement> _elements = new List<SimulatedElement>();
		private readonly ConcurrentBag<SimulatedLockManager> _lockManagers = new ConcurrentBag<SimulatedLockManager>();
		private readonly ConcurrentDictionary<DomDefinitionId, DomDefinition> _domDefinitions = new ConcurrentDictionary<DomDefinitionId, DomDefinition>();
		private readonly ConcurrentDictionary<DomBehaviorDefinitionId, DomBehaviorDefinition> _domBehaviorDefinitions = new ConcurrentDictionary<DomBehaviorDefinitionId, DomBehaviorDefinition>();

		private readonly DomSLNetMessageHandler _domSlNetMessageHandler = new DomSLNetMessageHandler(validateAgainstDefinition: false);
		private readonly ProfileParameterStore _profileParameterStore = new ProfileParameterStore();
		private readonly ResourceManagerStore _resourceManagerStore = new ResourceManagerStore();
		private readonly ConcurrentBag<SimulatedProtocol> _protocols = new ConcurrentBag<SimulatedProtocol>();
		private readonly ConcurrentDictionary<Guid, FunctionDefinition> _functionDefinitions = new ConcurrentDictionary<Guid, FunctionDefinition>();
		private readonly ConcurrentDictionary<string, ProtocolFunction> _protocolFunctions = new ConcurrentDictionary<string, ProtocolFunction>(StringComparer.OrdinalIgnoreCase);

		private readonly ConcurrentDictionary<string, SimulatedAutomationScript> _scripts = new ConcurrentDictionary<string, SimulatedAutomationScript>(StringComparer.OrdinalIgnoreCase);
		private readonly ConcurrentBag<ExecuteScriptMessage> _executedScripts = new ConcurrentBag<ExecuteScriptMessage>();
		private readonly ConcurrentDictionary<int, ConcurrentDictionary<int, SimulatedSchedulerTask>> _schedulerTasks = new ConcurrentDictionary<int, ConcurrentDictionary<int, SimulatedSchedulerTask>>();

		private int _nextElementId;

		/// <summary>
		/// Initializes a new instance of the <see cref="SimulatedDms"/> class.
		/// </summary>
		public SimulatedDms()
		{
			_domSlNetMessageHandler.OnInstancesChanged += (s, e) => NotifySubscriptions(e);
		}

		/// <summary>
		/// Gets the DOM message handler used to manage in-memory DOM objects.
		/// </summary>
		public DomSLNetMessageHandler DomHandler => _domSlNetMessageHandler;

		/// <summary>
		/// Gets or sets the maximum document size, in MB, reported by the simulated agent.
		/// </summary>
		public int MaxDocumentSizeInMegaBytes { get; set; } = 100;

		/// <summary>
		/// Gets or sets a value indicating whether the simulated agent starts a confirmed reservation whose start time
		/// has passed right away, mirroring how SRM promotes such a reservation to the ongoing status.
		/// </summary>
		public bool StartConfirmedReservationsImmediately
		{
			get => _resourceManagerStore.StartConfirmedReservationsImmediately;
			set => _resourceManagerStore.StartConfirmedReservationsImmediately = value;
		}

		/// <summary>
		/// Gets or sets the clock the simulated Resource Manager uses for rolling availability windows.
		/// </summary>
		internal Func<DateTimeOffset> ResourceManagerUtcNow
		{
			get => _resourceManagerStore.UtcNow;
			set => _resourceManagerStore.UtcNow = value ?? throw new ArgumentNullException(nameof(value));
		}

		/// <summary>
		/// Gets the Automation scripts that are registered on the simulated agent.
		/// </summary>
		public IReadOnlyCollection<SimulatedAutomationScript> Scripts => _scripts.Values.ToList();

		/// <summary>
		/// Gets the Automation script executions that were requested on the simulated agent, in the order they were received.
		/// </summary>
		public IReadOnlyCollection<ExecuteScriptMessage> ExecutedScripts => _executedScripts.ToList();

		/// <summary>
		/// Gets all scheduler tasks that currently exist on the simulated agents.
		/// </summary>
		public IReadOnlyCollection<SimulatedSchedulerTask> SchedulerTasks => _schedulerTasks.Values.SelectMany(tasks => tasks.Values).ToList();

		/// <summary>
		/// Registers an Automation script so that script lookups and script executions succeed, mirroring the
		/// installed state of a real DataMiner Agent.
		/// </summary>
		/// <param name="name">The script name.</param>
		/// <param name="folder">The folder the script is stored in.</param>
		/// <param name="parameters">The descriptions of the input parameters of the script.</param>
		/// <param name="dummies">The descriptions of the input dummies of the script.</param>
		public void AddScript(string name, string folder = null, IEnumerable<string> parameters = null, IEnumerable<string> dummies = null)
		{
			if (String.IsNullOrWhiteSpace(name))
			{
				throw new ArgumentException($"'{nameof(name)}' cannot be null or whitespace.", nameof(name));
			}

			_scripts[name] = new SimulatedAutomationScript(name, folder, parameters, dummies);
		}

		/// <summary>
		/// Registers a dynamic orchestration script that answers input information requests the way a MediaOps Live
		/// <c>DynamicOrchestrationScript</c> does.
		/// </summary>
		/// <param name="name">The script name.</param>
		/// <param name="inputs">Produces the input items of the script for the values that were already provided.</param>
		public void AddDynamicOrchestrationScript(string name, Func<OrchestrationInputValues, OrchestrationInputDefinition> inputs)
		{
			if (String.IsNullOrWhiteSpace(name))
			{
				throw new ArgumentException($"'{nameof(name)}' cannot be null or whitespace.", nameof(name));
			}

			_scripts[name] = new SimulatedAutomationScript(name, MediaOpsPlanSimulation.OrchestrationScriptFolder, null, null, inputs ?? throw new ArgumentNullException(nameof(inputs)));
		}

		/// <summary>
		/// Registers an installed application package so that installation checks succeed.
		/// </summary>
		/// <param name="name">The name of the application package.</param>
		/// <param name="version">The version of the application package.</param>
		public void AddApplicationPackage(string name, string version)
		{
			var appInfo = new InstalledAppInfo
			{
				AppInfo = new AppInfo
				{
					Name = name,
					DisplayName = name,
					Version = version,
					LastModifiedAt = DateTime.UtcNow,
				},
				InstallState = new AppInstallState
				{
					InstallStatus = AppInstallStatus.INSTALLED,
				},
			};

			_appPackages.Add(appInfo);
		}

		/// <summary>
		/// Registers a simulated element so that element existence and information lookups succeed.
		/// </summary>
		/// <param name="name">The element name.</param>
		/// <param name="dmaId">The DataMiner Agent ID hosting the element.</param>
		/// <param name="elementId">The element ID.</param>
		/// <param name="protocolName">The protocol name.</param>
		/// <param name="protocolVersion">The protocol version.</param>
		/// <returns>The created simulated element.</returns>
		public SimulatedElement AddElement(string name, int dmaId = 1, int elementId = 1, string protocolName = "Simulated Protocol", string protocolVersion = "Production")
		{
			var element = new SimulatedElement(dmaId, elementId, name, protocolName, protocolVersion);
			lock (_elements)
			{
				// Newest first, as the ConcurrentBag that was used before returned the most recently added element first.
				_elements.Insert(0, element);
			}

			return element;
		}

		/// <summary>
		/// Removes a simulated element, as if it was deleted from the DataMiner System.
		/// </summary>
		/// <param name="dmaId">The DataMiner Agent ID hosting the element.</param>
		/// <param name="elementId">The element ID.</param>
		/// <returns><see langword="true"/> when the element existed; otherwise, <see langword="false"/>.</returns>
		public bool RemoveElement(int dmaId, int elementId)
		{
			lock (_elements)
			{
				return _elements.RemoveAll(x => x.DmaId == dmaId && x.ElementId == elementId) > 0;
			}
		}

		private List<SimulatedElement> GetElements()
		{
			lock (_elements)
			{
				return _elements.ToList();
			}
		}

		/// <summary>
		/// Registers a simulated Skyline Lock Manager element. It answers the InterApp lock and unlock requests of the
		/// Skyline Lock Manager connector API with the lock semantics of the connector, so that code which coordinates
		/// through a Lock Manager element can run against this simulated system.
		/// </summary>
		/// <param name="name">The element name.</param>
		/// <param name="dmaId">The DataMiner Agent ID hosting the element.</param>
		/// <param name="elementId">The element ID. When omitted, an ID that no other element of the agent uses is chosen.</param>
		/// <returns>The created simulated element.</returns>
		/// <exception cref="ArgumentException">An element with the given DataMiner Agent and element ID already exists.</exception>
		public SimulatedElement AddLockManagerElement(string name, int dmaId = 1, int? elementId = null)
		{
			if (String.IsNullOrWhiteSpace(name))
			{
				throw new ArgumentException($"'{nameof(name)}' cannot be null or whitespace.", nameof(name));
			}

			var id = elementId ?? GetNextFreeElementId(dmaId);
			if (GetElements().Any(x => x.DmaId == dmaId && x.ElementId == id))
			{
				throw new ArgumentException($"An element with ID {dmaId}/{id} already exists.", nameof(elementId));
			}

			var element = AddElement(name, dmaId, id, SimulatedLockManager.ProtocolName);
			_lockManagers.Add(new SimulatedLockManager(this, element));

			return element;
		}

		/// <summary>
		/// Registers a connector (protocol) version so that protocol lookups
		/// (<see cref="GetProtocolsResponseMessage"/>) and element creation against that protocol succeed,
		/// mirroring the installed state of a real DataMiner Agent.
		/// </summary>
		/// <param name="name">The protocol name.</param>
		/// <param name="version">The protocol version.</param>
		/// <param name="type">The protocol type.</param>
		/// <param name="connectionType">The connection type string the connector exposes as its main port.</param>
		public void RegisterProtocol(string name, string version, ProtocolType type = ProtocolType.Virtual, string connectionType = "Virtual")
		{
			if (String.IsNullOrWhiteSpace(name))
			{
				throw new ArgumentException($"'{nameof(name)}' cannot be null or whitespace.", nameof(name));
			}

			if (String.IsNullOrWhiteSpace(version))
			{
				throw new ArgumentException($"'{nameof(version)}' cannot be null or whitespace.", nameof(version));
			}

			_protocols.Add(new SimulatedProtocol(name, version, type, connectionType));
		}

		/// <summary>
		/// Registers an active function definition for a connector so that protocol function lookups
		/// (<see cref="GetProtocolFunctionsResponseMessage"/>) and function definition lookups
		/// (<see cref="GetFunctionDefinitionsResponseMessage"/>) succeed, mirroring the installed state of
		/// a real DataMiner Agent.
		/// </summary>
		/// <param name="protocolName">The protocol name the function belongs to.</param>
		/// <param name="functionDefinition">The function definition to register.</param>
		public void RegisterProtocolFunction(string protocolName, FunctionDefinition functionDefinition)
		{
			if (String.IsNullOrWhiteSpace(protocolName))
			{
				throw new ArgumentException($"'{nameof(protocolName)}' cannot be null or whitespace.", nameof(protocolName));
			}

			if (functionDefinition is null)
			{
				throw new ArgumentNullException(nameof(functionDefinition));
			}

			_functionDefinitions[functionDefinition.GUID] = functionDefinition;

			var protocolFunction = _protocolFunctions.GetOrAdd(protocolName, name => new ProtocolFunction
			{
				ProtocolName = name,
				ProtocolFunctionVersions = new List<ProtocolFunctionVersion>
				{
					new ProtocolFunctionVersion
					{
						ProtocolName = name,
						Version = "1",
						Active = true,
						FunctionDefinitions = new List<FunctionDefinition>(),
					},
				},
			});

			// The derived FunctionDefinitions getter returns a freshly computed list, so mutating the
			// result of the getter is discarded. Read the current definitions, append, and assign back
			// so the setter persists them to the backing collection.
			var version = protocolFunction.ProtocolFunctionVersions[0];
			var functionDefinitions = version.FunctionDefinitions;
			functionDefinitions.Add(functionDefinition);
			version.FunctionDefinitions = functionDefinitions;
		}

		/// <summary>
		/// Registers the DOM definitions and behavior definitions of a module, mirroring the installed
		/// state a real DataMiner Agent has. This enables initial status assignment on creation and
		/// status transitions, just like a real DataMiner Agent.
		/// </summary>
		/// <param name="moduleId">The DOM module ID.</param>
		/// <param name="definitions">The DOM definitions of the module.</param>
		/// <param name="behaviorDefinitions">The DOM behavior definitions of the module.</param>
		public void RegisterDomModule(string moduleId, IEnumerable<DomDefinition> definitions, IEnumerable<DomBehaviorDefinition> behaviorDefinitions)
		{
			if (String.IsNullOrWhiteSpace(moduleId))
			{
				throw new ArgumentException($"'{nameof(moduleId)}' cannot be null or whitespace.", nameof(moduleId));
			}

			if (definitions is null)
			{
				throw new ArgumentNullException(nameof(definitions));
			}

			if (behaviorDefinitions is null)
			{
				throw new ArgumentNullException(nameof(behaviorDefinitions));
			}

			var definitionList = definitions.ToList();
			var behaviorList = behaviorDefinitions.ToList();

			foreach (var definition in definitionList)
			{
				_domDefinitions[definition.ID] = definition;
			}

			foreach (var behavior in behaviorList)
			{
				_domBehaviorDefinitions[behavior.ID] = behavior;
			}

			_domSlNetMessageHandler.SetDefinitions(moduleId, definitionList);
			_domSlNetMessageHandler.SetBehaviorDefinitions(moduleId, behaviorList);
		}

		/// <summary>
		/// Creates a DOM instance in the in-memory store, applying the initial status and computed
		/// name in the same way a real DataMiner Agent would. Used to seed sample data.
		/// </summary>
		/// <param name="instance">The DOM instance to create.</param>
		/// <returns>The created DOM instance, or <see langword="null"/> when the create failed.</returns>
		public DomInstance CreateDomInstance(DomInstance instance)
		{
			if (instance is null)
			{
				throw new ArgumentNullException(nameof(instance));
			}

			var request = new ManagerStoreCreateRequest<DomInstance>(instance)
			{
				ModuleId = instance.ID?.ModuleId,
			};

			if (TryHandleMessage(request, out var responses)
				&& responses.OfType<ManagerStoreCrudResponse<DomInstance>>().FirstOrDefault() is ManagerStoreCrudResponse<DomInstance> crudResponse)
			{
				return crudResponse.Objects.FirstOrDefault();
			}

			return null;
		}

		/// <summary>
		/// Creates a new in-memory <see cref="IConnection"/> backed by this <see cref="SimulatedDms"/>.
		/// </summary>
		/// <returns>The created connection.</returns>
		public SimulatedConnection CreateConnection()
		{
			var connection = new SimulatedConnection(this);
			_connections.Add(connection);

			return connection;
		}

		internal void NotifySubscriptions(EventMessage eventMessage)
		{
			if (eventMessage is null)
			{
				throw new ArgumentNullException(nameof(eventMessage));
			}

			foreach (var connection in _connections)
			{
				connection.NotifySubscriptions(eventMessage);
			}
		}

		internal bool TryHandleMessage(DMSMessage message, out IEnumerable<DMSMessage> responses)
		{
			if (message is null)
			{
				throw new ArgumentNullException(nameof(message));
			}

			DomFilterDateTimeNormalizer.Normalize(message);

			// A paged read on an agent uses the limit only as a hint for the page size, so it is stripped before
			// the DOM message handler applies it.
			if (DomInstancePagingStore.TryHandleMessage(message, _domSlNetMessageHandler, out var pagingResponse))
			{
				responses = new[] { pagingResponse };
				return true;
			}

			if (_domSlNetMessageHandler.TryHandleMessage(message, out var domResponse))
			{
				responses = new[] { domResponse };
				return true;
			}

			if (_profileParameterStore.TryHandleMessage(message, out var profileResponse))
			{
				responses = new[] { profileResponse };
				return true;
			}

			if (_resourceManagerStore.TryHandleMessage(message, out var resourceResponse))
			{
				responses = new[] { resourceResponse };
				return true;
			}

			switch (message)
			{
				case ManagerStoreReinitializeCustomManagerRequest _:
					// Schema changes are applied immediately by the DOM handler; there is no manager process to restart.
					responses = new DMSMessage[] { new ManagerStoreReinitializeCustomManagerResponse { TraceData = new TraceData() } };
					return true;

				case ImpersonateMessage msg:
					responses = HandleMessage(msg);
					return true;

				case GetLiteElementInfo msg:
					responses = HandleMessage(msg);
					return true;

				case GetElementByIDMessage msg:
					responses = HandleMessage(msg);
					return true;

				case GetElementByNameMessage msg:
					responses = HandleMessage(msg);
					return true;

				case GetInstalledAppPackagesRequest msg:
					responses = HandleMessage(msg);
					return true;

				case GetInfoMessage msg:
					responses = HandleMessage(msg);
					return true;

				case GetDataMinerByIDMessage msg:
					responses = HandleMessage(msg);
					return true;

				case GetAgentBuildInfo msg:
					responses = HandleMessage(msg);
					return true;

				case AddElementMessage msg:
					responses = HandleMessage(msg);
					return true;

				case GetProtocolMessage msg:
					responses = HandleMessage(msg);
					return true;

				case GetProtocolFunctionsMessage msg:
					responses = HandleMessage(msg);
					return true;

				case GetFunctionDefinitionsRequestMessage msg:
					responses = HandleMessage(msg);
					return true;

				case GetScriptInfoMessage msg:
					responses = HandleMessage(msg);
					return true;

				case GetAutomationInfoMessage msg:
					responses = HandleMessage(msg);
					return true;

				case ExecuteScriptMessage msg:
					responses = HandleMessage(msg);
					return true;

				case SetSchedulerInfoMessage msg:
					responses = HandleMessage(msg);
					return true;

				case SetParameterMessage msg when TryHandleLockManagerMessage(msg):
					responses = Array.Empty<DMSMessage>();
					return true;

				case SetParameterMessage _:
					// Fire-and-forget parameter set (for example enabling a DVE row). No response is
					// expected by the caller, so acknowledge it without producing one.
					responses = Array.Empty<DMSMessage>();
					return true;

				default:
					responses = Array.Empty<DMSMessage>();
					return false;
			}
		}

		private IEnumerable<DMSMessage> HandleMessage(ImpersonateMessage msg)
		{
			var responses = new List<DMSMessage>();

			foreach (var clientRequestMessage in msg.Messages)
			{
				if (TryHandleMessage(clientRequestMessage, out var msgResponses))
				{
					responses.AddRange(msgResponses);
				}
			}

			return responses;
		}

		private IEnumerable<DMSMessage> HandleMessage(GetInstalledAppPackagesRequest msg)
		{
			yield return new GetInstalledAppPackagesResponse
			{
				InstalledAppPackages = _appPackages.ToList(),
			};
		}

		private IEnumerable<DMSMessage> HandleMessage(GetLiteElementInfo msg)
		{
			IEnumerable<SimulatedElement> elements = GetElements();

			if (!String.IsNullOrEmpty(msg.ProtocolName))
			{
				elements = elements.Where(x => String.Equals(x.ProtocolName, msg.ProtocolName));
			}

			foreach (var element in elements)
			{
				yield return element.ToLiteElementInfo();
			}
		}

		private IEnumerable<DMSMessage> HandleMessage(GetElementByIDMessage msg)
		{
			var element = GetElements().FirstOrDefault(x => x.DmaId == msg.DataMinerID && x.ElementId == msg.ElementID);

			if (element != null)
			{
				yield return element.ToElementInfo();
			}
		}

		private IEnumerable<DMSMessage> HandleMessage(GetElementByNameMessage msg)
		{
			var element = GetElements().FirstOrDefault(x => String.Equals(x.Name, msg.ElementName));

			if (element != null)
			{
				yield return element.ToElementInfo();
			}
		}

		private IEnumerable<DMSMessage> HandleMessage(GetInfoMessage msg)
		{
			switch (msg.Type)
			{
				case InfoType.DataMinerInfo:
					yield return new GetDataMinerInfoResponseMessage
					{
						ID = 1,
					};
					break;

				case InfoType.Protocols:
					foreach (var protocolGroup in _protocols.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
					{
						var first = protocolGroup.First();

						yield return new GetProtocolsResponseMessage
						{
							Protocol = first.Name,
							Type = first.Type,
							Versions = protocolGroup.Select(x => x.Version).ToArray(),
							VersionDetails = protocolGroup.Select(x => new ProtocolVersionDetails
							{
								Version = x.Version,
								ReferencedProtocol = x.Version,
							}).ToArray(),
						};
					}

					break;

				case InfoType.GeneralInfoMessage:
					yield return new GeneralInfoEventMessage
					{
						MaxDocumentSize = MaxDocumentSizeInMegaBytes,
					};
					break;

				case InfoType.Scripts:
					yield return new GetScriptsResponseMessage
					{
						Scripts = _scripts.Values.Select(x => x.Name).ToArray(),
					};
					break;

				case InfoType.SchedulerTasks:
					yield return new GetSchedulerTasksResponseMessage
					{
						Tasks = new ArrayList(SchedulerTasks.Select(x => x.ToSchedulerTask()).ToList()),
					};
					break;

				default:
					throw new NotSupportedException($"Unsupported InfoType: {msg.Type}");
			}
		}

		private IEnumerable<DMSMessage> HandleMessage(GetScriptInfoMessage msg)
		{
			if (!_scripts.TryGetValue(msg.Name, out var script))
			{
				throw new InvalidOperationException(
					$"Script '{msg.Name}' is not registered. Register it with {nameof(AddScript)}() before it is used. " +
					$"Registered scripts: [{String.Join(", ", _scripts.Keys)}]");
			}

			var nextId = 1;

			yield return new GetScriptInfoResponseMessage
			{
				Name = script.Name,
				Folder = script.Folder,
				Type = AutomationScriptType.Automation,
				Parameters = script.Parameters.Select(x => new AutomationParameterInfo { Description = x, ParameterId = nextId++ }).ToArray(),
				Dummies = script.Dummies.Select(x => new AutomationProtocolInfo { Description = x, ProtocolId = nextId++, ProtocolName = "Protocol", ProtocolVersion = "Production" }).ToArray(),
				Memories = Array.Empty<AutomationMemoryInfo>(),

				// Only dynamic orchestration scripts expose a C# block, so callers only request their script info.
				Exes = script.HasDynamicInputs
					? new[] { new AutomationExeInfo { Type = AutomationExeType.CSharpCode } }
					: Array.Empty<AutomationExeInfo>(),
			};
		}

		private IEnumerable<DMSMessage> HandleMessage(GetAutomationInfoMessage msg)
		{
			if (msg.What != (int)AutomationInfoType.ScriptFolders)
			{
				throw new NotSupportedException($"Unsupported AutomationInfoType: {msg.What}");
			}

			var folders = _scripts.Values
				.GroupBy(x => x.Folder, StringComparer.OrdinalIgnoreCase)
				.Select(group => new SA(new[] { group.Key }.Concat(group.Select(x => x.Name)).ToArray()))
				.ToArray();

			yield return new GetAutomationInfoResponseMessage
			{
				psaRet = new PSA { Psa = folders },
			};
		}

		private IEnumerable<DMSMessage> HandleMessage(ExecuteScriptMessage msg)
		{
			if (!_scripts.TryGetValue(msg.ScriptName, out var script))
			{
				throw new InvalidOperationException(
					$"Script '{msg.ScriptName}' is not registered. Register it with {nameof(AddScript)}() before it is used. " +
					$"Registered scripts: [{String.Join(", ", _scripts.Keys)}]");
			}

			_executedScripts.Add(msg);

			if (script.HasDynamicInputs && TryGetScriptInfoRequest(msg, out var providedValues))
			{
				var scriptInfo = new OrchestrationScriptInfo
				{
					InputDefinition = OrchestrationInputDefinition.Evaluate(script.Inputs, providedValues),
				};

				yield return new ExecuteScriptResponseMessage
				{
					saRet = new SA(new[] { "0" }),
					EntryPointResult = new AutomationEntryPointResult(new RequestScriptInfoOutput
					{
						Data = new Dictionary<string, string> { [ScriptInfoOutputKey] = JsonConvert.SerializeObject(scriptInfo) },
					}),
				};

				yield break;
			}

			// The simulation records the execution request; it does not run any script logic.
			yield return new ExecuteScriptResponseMessage
			{
				saRet = new SA(new[] { "0" }),
			};
		}

		private static bool TryGetScriptInfoRequest(ExecuteScriptMessage msg, out OrchestrationInputValues providedValues)
		{
			providedValues = OrchestrationInputValues.Empty;

			var metadata = msg.CustomEntryPoint?.Parameters?.OfType<RequestScriptInfoInput>().FirstOrDefault()?.Data;

			if (metadata == null
				|| !metadata.TryGetValue(ScriptActionKey, out var action)
				|| !String.Equals(action, ScriptInfoAction, StringComparison.Ordinal))
			{
				return false;
			}

			if (metadata.TryGetValue(ScriptInputKey, out var serializedInput) && !String.IsNullOrWhiteSpace(serializedInput))
			{
				var input = JsonConvert.DeserializeObject<SimulatedScriptInput>(serializedInput);
				providedValues = new OrchestrationInputValues(input?.InputValues);
			}

			return true;
		}

		private IEnumerable<DMSMessage> HandleMessage(SetSchedulerInfoMessage msg)
		{
			var tasks = _schedulerTasks.GetOrAdd(msg.DataMinerID, _ => new ConcurrentDictionary<int, SimulatedSchedulerTask>());

			const int deleteTask = 3;
			int returnId;

			if (msg.What == deleteTask)
			{
				tasks.TryRemove(Convert.ToInt32(msg.Info), out _);
				returnId = 0;
			}
			else
			{
				// An update carries the ID of the task to update as the first general info field; a create does not.
				var generalInfo = msg.Ppsa.Ppsa[0].Psa[0].Sa;
				returnId = Int32.TryParse(generalInfo[0], out var taskId) ? taskId : GetFirstAvailableSchedulerTaskId(tasks);

				tasks[returnId] = new SimulatedSchedulerTask(msg.DataMinerID, returnId, msg);
			}

			yield return new SetSchedulerInfoResponseMessage
			{
				iRet = returnId,
			};
		}

		private static int GetFirstAvailableSchedulerTaskId(ConcurrentDictionary<int, SimulatedSchedulerTask> tasks)
		{
			var id = 1;

			while (tasks.ContainsKey(id))
			{
				id++;
			}

			return id;
		}

		private IEnumerable<DMSMessage> HandleMessage(GetDataMinerByIDMessage msg)
		{
			yield return new GetDataMinerInfoResponseMessage
			{
				ID = msg.ID,
				ComputerName = $"SimulatedHost{msg.ID}",
				Name = $"Simulated Agent {msg.ID}",
			};
		}

		private IEnumerable<DMSMessage> HandleMessage(GetAgentBuildInfo msg)
		{
			yield return new BuildInfoResponse
			{
				Agents = new[]
				{
					new BuildInfoAgent
					{
						RawVersion = "10.5.6",
						DataMinerID = msg.DataMinerID,
					},
				},
			};
		}

		private IEnumerable<DMSMessage> HandleMessage(AddElementMessage msg)
		{
			var dmaId = msg.DataMinerID > 0 ? msg.DataMinerID : 1;
			var elementId = GetNextFreeElementId(dmaId);

			lock (_elements)
			{
				_elements.Insert(0, new SimulatedElement(dmaId, elementId, msg.ElementName, msg.ProtocolName, msg.ProtocolVersion));
			}

			yield return new AddElementResponseMessage(elementId);
		}

		private int GetNextFreeElementId(int dmaId)
		{
			int elementId;

			do
			{
				elementId = Interlocked.Increment(ref _nextElementId);
			}
			while (GetElements().Any(x => x.DmaId == dmaId && x.ElementId == elementId));

			return elementId;
		}

		private bool TryHandleLockManagerMessage(SetParameterMessage message)
		{
			return _lockManagers.Any(x => x.TryHandle(message));
		}

		private IEnumerable<DMSMessage> HandleMessage(GetProtocolMessage msg)
		{
			var protocol = _protocols.FirstOrDefault(x =>
				String.Equals(x.Name, msg.Protocol, StringComparison.OrdinalIgnoreCase) &&
				String.Equals(x.Version, msg.Version, StringComparison.OrdinalIgnoreCase));

			if (protocol == null)
			{
				yield break;
			}

			yield return new GetProtocolInfoResponseMessage
			{
				Name = protocol.Name,
				Version = protocol.Version,
				Type = protocol.ConnectionType,
			};
		}

		private IEnumerable<DMSMessage> HandleMessage(GetProtocolFunctionsMessage msg)
		{
			var functions = _protocolFunctions.Values.AsEnumerable();

			if (!String.IsNullOrEmpty(msg.ProtocolNameFilter))
			{
				functions = functions.Where(x => String.Equals(x.ProtocolName, msg.ProtocolNameFilter, StringComparison.OrdinalIgnoreCase));
			}

			yield return new GetProtocolFunctionsResponseMessage
			{
				Functions = functions.ToList(),
				Success = true,
			};
		}

		private IEnumerable<DMSMessage> HandleMessage(GetFunctionDefinitionsRequestMessage msg)
		{
			var functionDefinitions = new List<SystemFunctionDefinition>();

			foreach (var id in msg.FunctionDefinitionIds ?? new List<FunctionDefinitionID>())
			{
				if (_functionDefinitions.TryGetValue(id.Id, out var functionDefinition))
				{
					functionDefinitions.Add(functionDefinition);
				}
			}

			yield return new GetFunctionDefinitionsResponseMessage(functionDefinitions)
			{
				Success = true,
			};
		}

		private sealed class SimulatedScriptInput
		{
			public Dictionary<string, OrchestrationInputValue> InputValues { get; set; }
		}
	}
}
