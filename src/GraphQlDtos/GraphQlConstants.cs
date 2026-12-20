namespace GraphQlDtos;

/// <remarks>
///     Every query that selects runtime entities without a key (<c>rtId</c>/<c>rtIds</c>) carries <c>first</c> within
///     the limit of the runtime query guard (1000, AB#8898): the by-name lookups ask for <c>first: 1</c> because the
///     name, client id or slug is unique (AB#8906). <c>GraphQlConstantsTests</c> checks this.
/// </remarks>
public static class GraphQlConstants
{
    /// <summary>
    ///     The mirror role list (<c>Client.MirrorRoleNames</c>, System.Identity 3.9.0) of a client by client id; read by
    ///     <c>GetClientMirrorRoles</c>. Names only, never a secret.
    /// </summary>
    public const string GetClientMirrorRoleNamesByClientId = @"
      query getClientMirrorRoleNamesByClientId($clientId: SimpleScalar!) {
        runtime {
          systemIdentityClient(
            first: 1
            fieldFilter: [
              { attributePath: ""clientId"", operator: EQUALS, comparisonValue: $clientId }
            ]
          ) {
            totalCount
            items {
              rtId
              clientId
              mirrorRoleNames
            }
          }
        }
      }";

    /// <summary>
    ///     The runtime id of an API scope by name: the CK methods of <c>System.Identity/ApiScope</c> address the scope by
    ///     runtime id, the identity REST DTO carries none.
    /// </summary>
    public const string GetApiScopeRtIdByName = @"
      query getApiScopeRtIdByName($name: SimpleScalar!) {
        runtime {
          systemIdentityApiScope(
            first: 1
            fieldFilter: [
              { attributePath: ""name"", operator: EQUALS, comparisonValue: $name }
            ]
          ) {
            totalCount
            items {
              rtId
            }
          }
        }
      }";

    /// <summary>
    ///     The runtime id of an API resource by name: the CK methods of <c>System.Identity/ApiResource</c> address the
    ///     resource by runtime id, the identity REST DTO carries none.
    /// </summary>
    public const string GetApiResourceRtIdByName = @"
      query getApiResourceRtIdByName($name: SimpleScalar!) {
        runtime {
          systemIdentityApiResource(
            first: 1
            fieldFilter: [
              { attributePath: ""name"", operator: EQUALS, comparisonValue: $name }
            ]
          ) {
            totalCount
            items {
              rtId
            }
          }
        }
      }";

    /// <summary>
    ///     The CK type of a workload by runtime id: the workload methods of <c>System.Communication</c> are declared on the
    ///     abstract <c>DeployableWorkload</c> and run through the method client of the concrete type (Adapter, AdapterPool,
    ///     Application or AgentHostWorkload).
    /// </summary>
    public const string GetDeployableWorkloadCkTypeById = @"
      query getDeployableWorkloadCkTypeById($rtId: OctoObjectId!) {
        runtime {
          systemCommunicationDeployableWorkload(rtId: $rtId) {
            totalCount
            items {
              rtId
              ckTypeId
            }
          }
        }
      }";

    /// <summary>
    ///     The CK type of an archive by runtime id: the lifecycle and column methods of <c>System.StreamData</c> are declared
    ///     on the abstract <c>Archive</c> and run through the method client of the concrete type (RawArchive,
    ///     TimeRangeArchive or RollupArchive).
    /// </summary>
    public const string GetArchiveCkTypeById = @"
      query getArchiveCkTypeById($rtId: OctoObjectId!) {
        runtime {
          systemStreamDataArchive(rtId: $rtId) {
            totalCount
            items {
              rtId
              ckTypeId
            }
          }
        }
      }";

    public const string GetNotifications = @"query getNotifications(
          $after: String
          $first: Int
          $searchFilter: SearchFilter
          $fieldFilters: [FieldFilter]
          $sort: [Sort]
        ) {
          systemNotificationMessageConnection(
            after: $after
            first: $first
            searchFilter: $searchFilter
            fieldFilter: $fieldFilters
            sortOrder: $sort
          ) {
            totalCount
            items {
              rtId
            }
          }
        }";

    public const string GetFixupScriptsQuery = @"
      query getFixups (
        $after: String
        $first: Int
        $rtIds: [OctoObjectIdType]
        $searchFilter: SearchFilter
        $fieldFilters: [FieldFilter]
        $sort: [Sort]
      ) {
        runtime {
          systemBotFixup(
            after: $after
            first: $first
            rtIds: $rtIds
            searchFilter: $searchFilter
            fieldFilter: $fieldFilters
            sortOrder: $sort
          ) {
            totalCount
            items {
              rtId
              ckTypeId
              rtVersion
              name
              enabled
              isApplied
              appliedAt
              isSuccess
            }
          }
        }
      }";

    public const string GetFixupScriptsDetailsQuery = @"
      query getFixups (
        $rtId: OctoObjectIdType!
      ) {
        runtime {
          systemBotFixup(
            rtId: $rtId
          ) {
            totalCount
            items {
              rtId
              ckTypeId
              rtVersion
              name
              enabled
              script
              isApplied
              appliedAt
              isSuccess
              error
              output
            }
          }
        }
      }";

    public const string GetFixupScriptByName = @"
      query getFixupScriptByName($name: SimpleScalar!) {
        runtime {
          systemBotFixup(
            first: 1
            fieldFilter: [
              { attributePath: ""name"", operator: EQUALS, comparisonValue: $name }
            ]
          ) {
            totalCount
            items {
              rtId
              ckTypeId
              rtVersion
              name
              enabled
              script
              isApplied
              appliedAt
              isSuccess
              error
              output
            }
          }
        }
    }";

    public const string CreateFixupScript = @"
      mutation createEntity($entity: SystemBotFixupInput!) {
        runtime {
          systemBotFixups {
            create(entities: [$entity]) {
              rtId
              ckTypeId
              rtVersion
              name
              enabled
              script
              isApplied
              appliedAt
              isSuccess
              error
              output
            }
          }
        }
      }";

    public const string UpdateFixupScript = @"
      mutation updateFixupScript($entity: SystemBotFixupInputUpdate!) {
        runtime {
          systemBotFixups {
            update(entities: [$entity]) {
              rtId
              ckTypeId
              rtVersion
              name
              enabled
              script
              isApplied
              appliedAt
              isSuccess
              error
              output
            }
          }
        }
      }";
}