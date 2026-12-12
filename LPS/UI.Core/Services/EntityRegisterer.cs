using Grpc.Net.Client;
using LPS.Domain;
using LPS.Infrastructure.Entity;
using LPS.Infrastructure.GRPCClients;
using LPS.Infrastructure.GRPCClients.Factory;
using LPS.Infrastructure.Nodes;
using LPS.Protos.Shared;

namespace LPS.UI.Core.Services
{
    internal class EntityRegisterer
    {
        IClusterConfiguration _clusterConfiguration;
        IEntityDiscoveryService _entityDiscoveryService;
        private readonly INodeMetadata _nodeMetaData;
        INodeRegistry _nodeRegistry; IRuntimeEntityRegistryService _runtimeEntityRegistryService;
        ICustomGrpcClientFactory _customGrpcClientFactory;
        public EntityRegisterer(IClusterConfiguration clusterConfiguration,
            INodeMetadata nodeMetaData, 
            IEntityDiscoveryService entityDiscoveryService, 
            INodeRegistry nodeRegistry, IRuntimeEntityRegistryService runtimeEntityRegistryService,
            ICustomGrpcClientFactory customGrpcClientFactory) 
        { 
            _clusterConfiguration = clusterConfiguration;
            _nodeMetaData = nodeMetaData;
            _nodeRegistry = nodeRegistry;
            _entityDiscoveryService = entityDiscoveryService;
            _customGrpcClientFactory = customGrpcClientFactory;
            _runtimeEntityRegistryService = runtimeEntityRegistryService;
        }

        public async ValueTask RegisterEntitiesAsync(Plan plan)
        {
            // TODO: This _runtimeEntityRegistryService registration logic na possibly the whole RegisterEntities logic should eventually called during the setup process not the execution.
            // For now, it remains here to maintain development momentum, since there’s no database logic or EF implementation yet.
            // The service is used to register and retrieve entities during execution, particularly for resolving local entities 
            // For example, when operating in distributed mode.
            _runtimeEntityRegistryService.Add(plan);
            var grpcClient = _customGrpcClientFactory.GetClient<GrpcEntityDiscoveryClient>(_clusterConfiguration.MasterNodeIP);
            foreach (var round in plan.GetReadOnlyRounds())
            {
                _runtimeEntityRegistryService.Add(round);
                foreach (var iteration in round.GetReadOnlyIterations())
                {
                    if (iteration is HttpIteration httpIteration)
                    {
                        _runtimeEntityRegistryService.Add(httpIteration);

                        for (var index = 0; index < httpIteration.HttpRequests.Count; index++)
                        {
                            var httpRequest = httpIteration.HttpRequests[index];
                            _runtimeEntityRegistryService.Add(httpRequest);
                            var fqdn = $"plan/{plan.Name}/round/{round.Name}/Iteration/{iteration.Name}" +
                                (httpIteration.IsRequestSequence && index > 0 ? $"/page/{index}" : string.Empty);
                            _entityDiscoveryService.AddEntityDiscoveryRecord(fqdn, round.Id, iteration.Id, httpRequest.Id, _nodeRegistry.GetLocalNode());
                            if (_nodeMetaData.NodeType != Infrastructure.Nodes.NodeType.Master)
                            {
                                var request = new Protos.Shared.EntityDiscoveryRecord
                                {
                                    FullyQualifiedName = fqdn,
                                    RoundId = round.Id.ToString(),
                                    IterationId = iteration.Id.ToString(),
                                    RequestId = httpRequest.Id.ToString(),
                                    Node = new Protos.Shared.Node
                                    {
                                        Name = _nodeMetaData.NodeName,
                                        NodeIP = _nodeMetaData.NodeIP,
                                    }
                                };

                               await grpcClient.AddEntityDiscoveryRecordAsync(request);// register on the master
                            }
                        }
                    }
                    else { 
                        throw new NotImplementedException();
                    }
                }
            }
        }
    }
}
