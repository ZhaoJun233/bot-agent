using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BotAgent.Panel;

internal static partial class ZbaOpenApi
{
    internal static JsonObject Build(IReadOnlyList<ZbaRouteInfo> routes, JsonObject contributions)
    {
        var schemas = BaseSchemas();
        foreach (var (name, schema) in contributions) schemas.Add(name, schema?.DeepClone());
        var paths = new JsonObject();
        foreach (var route in routes)
        {
            var path = paths[route.Template] as JsonObject ?? new JsonObject();
            paths[route.Template] = path;

            var operation = new JsonObject
            {
                ["operationId"] = route.OperationId,
                ["summary"] = route.Summary,
                ["tags"] = new JsonArray(Tag(route.Template)),
                ["security"] = route.Public ? new JsonArray() : new JsonArray(new JsonObject { ["bearerAuth"] = new JsonArray() }),
                ["responses"] = Responses(route),
                ["x-zba-scope"] = route.Scope == ZbaScope.Admin ? "admin" : "read"
            };

            var parameters = Parameters(route.Template);
            if (parameters.Count > 0) operation["parameters"] = parameters;
            if (route.RequestSchema is not null)
            {
                operation["requestBody"] = new JsonObject
                {
                    ["required"] = true,
                    ["content"] = new JsonObject
                    {
                        ["application/json"] = new JsonObject
                        {
                            ["schema"] = Ref(route.RequestSchema)
                        }
                    }
                };
            }

            path[route.Method.ToLowerInvariant()] = operation;
        }

        return new JsonObject
        {
            ["openapi"] = "3.1.0",
            ["info"] = new JsonObject
            {
                ["title"] = "Z-bot Backend API",
                ["version"] = ZbaContract.Version,
                ["description"] = "ZBA v1. 认证仅使用 Bearer；写路径不使用 Cookie。未列出的路径、字段和动作一律拒绝。"
            },
            ["servers"] = new JsonArray(new JsonObject { ["url"] = "/" }),
            ["paths"] = paths,
            ["components"] = new JsonObject
            {
                ["securitySchemes"] = new JsonObject
                {
                    ["bearerAuth"] = new JsonObject
                    {
                        ["type"] = "http",
                        ["scheme"] = "bearer",
                        ["description"] = "BOTAGENT_ZBA_TOKEN 为管理员；BOTAGENT_ZBA_READ_TOKEN 为只读。"
                    }
                },
                ["schemas"] = schemas
            }
        };
    }

    internal static JsonObject BaseSchemas() => SchemasWithImports();

    private static JsonArray Parameters(string template)
    {
        var parameters = new JsonArray();
        foreach (Match match in ParameterPattern().Matches(template))
        {
            parameters.Add(new JsonObject
            {
                ["name"] = match.Groups[1].Value,
                ["in"] = "path",
                ["required"] = true,
                ["schema"] = new JsonObject
                {
                    ["type"] = "string",
                    ["pattern"] = "^[A-Za-z0-9._~-]{1,128}$"
                }
            });
        }

        if (template == "/zba/v1/logs/feed") parameters.Add(LogFeedCursorParameter());
        if (template == "/zba/v1/agent/directories")
        {
            parameters.Add(new JsonObject
            {
                ["name"] = "targetId",
                ["in"] = "query",
                ["required"] = false,
                ["schema"] = String()
            });
            parameters.Add(new JsonObject
            {
                ["name"] = "path",
                ["in"] = "query",
                ["required"] = false,
                ["schema"] = String()
            });
        }
        if (template == "/zba/v1/agent/sessions/{id}/stream")
        {
            parameters.Add(new JsonObject
            {
                ["name"] = "afterSeq",
                ["in"] = "query",
                ["required"] = false,
                ["schema"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 }
            });
            parameters.Add(new JsonObject
            {
                ["name"] = "epoch",
                ["in"] = "query",
                ["required"] = false,
                ["schema"] = new JsonObject { ["type"] = "string", ["maxLength"] = 64 }
            });
        }
        return parameters;
    }

    private static JsonObject Responses(ZbaRouteInfo route)
    {
        var responses = StandardResponses(route);
        string? schema = route.ResponseSchema switch
        {
            "ConfigurationReadResult" or "ConfigurationSaveResult" or "ConfigurationFindResult" => route.ResponseSchema,
            "ZbaHealth" => route.ResponseSchema,
            _ => null,
        };
        if (schema is null) return responses;
        var statuses = schema == "ZbaHealth" ? new[] { "503" }
            : new[] { "400", "403", "404", "409", "410", "429", "503" };
        foreach (var status in statuses)
            responses[status]!["content"]!["application/json"]!["schema"] = new JsonObject
            { ["anyOf"] = new JsonArray(Ref(schema), Ref("ZbaErrorBody")) };
        return responses;
    }

    private static JsonObject StandardResponses(ZbaRouteInfo route)
    {
        var successMediaType = route.OperationId == "agent.sessions.stream"
            ? "text/event-stream"
            : "application/json";
        return new()
        {
            ["200"] = new JsonObject
            {
                ["description"] = "成功",
                ["content"] = new JsonObject
                {
                    [successMediaType] = new JsonObject { ["schema"] = Ref(route.ResponseSchema) }
                }
            },
            ["400"] = Error("请求无效"),
            ["401"] = Error("未认证"),
            ["403"] = Error("权限不足"),
            ["404"] = Error("不存在"),
            ["405"] = Error("方法不允许"),
            ["409"] = Error("版本冲突 / 动作不支持"),
            ["410"] = Error("操作键已过期"),
            ["422"] = Error("动作不支持"),
            ["429"] = Error("容量或认证失败次数超限"),
            ["503"] = Error("存储不可用或服务未配置")
        };
    }

    private static JsonObject Error(string description) => new()
    {
        ["description"] = description,
        ["content"] = new JsonObject
        {
            ["application/json"] = new JsonObject { ["schema"] = Ref("ZbaErrorBody") }
        }
    };

    private static JsonObject Ref(string name) => new() { ["$ref"] = "#/components/schemas/" + name };

    private static string Tag(string template)
    {
        var parts = template.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? parts[2] : "zba";
    }

    private static JsonObject Schemas() => new()
    {
        ["ZbaErrorBody"] = Object(("error", Ref("ZbaError"))),
        ["ZbaLogEntry"] = Object(("time", Integer()), ("level", String()), ("source", String()),
            ("message", String()), ("redacted", Boolean())),
        ["ZbaLogPage"] = Object(("items", Array(Ref("ZbaLogEntry"))), ("capacity", Integer())),
        ["ZbaLogFeedEntry"] = LogFeedEntrySchema(),
        ["ZbaLogFeedPage"] = LogFeedPageSchema(),
        ["ZbaError"] = Object(("code", String()), ("message", String()), ("reason", NullableString()), ("backendCode", Integer())),
        ["ZbaHealth"] = Object(("status", String()), ("ready", Boolean()), ("configured", Boolean()),
            ("contractVersion", String()), ("checkedAt", String())),
        ["ZbaMeta"] = Object(("contractVersion", String()), ("serverVersion", String()), ("authentication", String()),
            ("scopes", Array(String())), ("sse", Boolean()), ("mcpManagement", Boolean()),
            ("dockerManagement", Boolean()), ("maxBodyBytes", Integer()), ("instanceId", String()),
            ("features", Array(String()))),
        ["ZbaStatus"] = Object(("state", String()), ("ready", Boolean()), ("version", String()),
            ("startedAt", String()), ("updatedAt", String()), ("configurationVersion", NullableString()),
            ("configurationApplyState", String()), ("components", Array(Ref("ZbaComponent"))),
            ("recentErrors", Array(Ref("ZbaErrorSummary")))),
        ["ZbaComponent"] = Object(("id", String()), ("kind", String()), ("displayName", String()),
            ("state", String()), ("available", Boolean()), ("reasonCode", NullableString()), ("updatedAt", NullableString())),
        ["ZbaErrorSummary"] = Object(("at", String()), ("scope", String()), ("code", String())),
        ["ZbaConfigurationReadRequest"] = RequiredObject(new[] { "kind" }, ("kind", Integer())),
        ["ZbaSessionSummary"] = Object(("id", String()), ("name", String()), ("backend", String()),
            ("current", Boolean()), ("turns", Integer()), ("historyChars", Integer()),
            ("createdAt", String()), ("updatedAt", String()), ("autoNamed", Boolean())),
        ["ZbaSessionPage"] = Object(("sourceKey", String()), ("items", Array(Ref("ZbaSessionSummary"))),
            ("nextCursor", NullableString())),
        ["ZbaSessionEnsureRequest"] = RequiredObject(new[] { "sourceKey" }, ("sourceKey", String())),
        ["ZbaSessionEnsureResult"] = Object(("session", Ref("ZbaSessionSummary")), ("created", Boolean())),
        ["ZbaConfigurationFindRequest"] = RequiredObject(new[] { "key" }, ("key", Ref("ConfigurationOperationKey"))),
        ["ZbaCapabilityInspectRequest"] = RequiredObject(new[] { "key" }, ("key", Ref("ManagedObjectKey"))),
        ["ZbaConfigurationSaveRequest"] = RequiredObject(
            new[] { "contractRevision", "expectedVersion", "key", "changes", "secrets" },
            ("contractRevision", String()), ("expectedVersion", String()), ("key", Ref("ConfigurationOperationKey")),
            ("changes", Ref("ConfigurationPatch")), ("secrets", Array(Ref("ZbaSecretEdit")))),
        // 目标二选一（slot / credentialKey），因此只在 required 里保留 kind；
        // 恰好一个的约束由服务端校验，schema 只表达字段形状。
        ["ZbaSecretEdit"] = RequiredObject(new[] { "kind" },
            ("kind", Integer()), ("slot", NullableInteger()), ("credentialKey", NullableString()),
            ("value", NullableString())),
        ["ConfigurationOperationKey"] = new JsonObject
        {
            ["type"] = "string",
            ["pattern"] = "^cfg1:[0-9a-f]{32}:[0-9]+:[0-9a-f]{32}$",
            ["description"] = "配置操作键；缺失或格式不符会被拒绝。"
        },
        ["ManagedOperationKey"] = new JsonObject
        {
            ["type"] = "string",
            ["pattern"] = "^mg1:[0-9a-f]{32}:[0-9]+:[0-9a-f]{32}$",
            ["description"] = "管理操作键；缺失或格式不符会被拒绝。"
        },
        ["ManagedObjectKey"] = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "kind = driver | plugin | provider | device | mcp；具体键字段随 kind 变化。",
            ["required"] = new JsonArray("kind"),
            ["properties"] = new JsonObject { ["kind"] = String(), ["key"] = new JsonObject { ["type"] = "object" } }
        },
        ["ManagedPageRequest"] = Object(("kind", Integer()), ("limit", Integer()), ("cursor", NullableString())),
        ["ConfigurationPatch"] = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "Core ConfigurationPatch；未列出的字段保持 Keep，未知字段拒绝。",
            ["additionalProperties"] = true
        },
        ["ZbaConfigurationValidationRequest"] = RequiredObject(
            new[] { "contractRevision", "expectedVersion", "changes", "secrets" },
            ("contractRevision", String()), ("expectedVersion", String()), ("changes", Ref("ConfigurationPatch")),
            ("secrets", Array(Ref("ZbaSecretEdit")))),
        ["ManagedExecuteRequest"] = RequiredObject(
            new[] { "contractRevision", "expectedDescriptorRevision", "key", "command" },
            ("contractRevision", String()), ("expectedDescriptorRevision", String()),
            ("key", Ref("ManagedOperationKey")), ("command", new JsonObject { ["type"] = "object" })),
        ["ManagedPage"] = Object(("code", Integer()), ("items", Array(Ref("ManagedDescriptor"))),
            ("nextCursor", NullableString()), ("descriptorRevision", String())),
        ["ManagedDescriptor"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
        ["ManagedInspectResult"] = Object(("code", Integer()), ("descriptor", Ref("ManagedDescriptor")),
            ("messaging", Ref("MessagingCapabilitySnapshot"))),
        ["MessagingCapabilitySnapshot"] = Object(("observedAt", String()), ("items", Array(Ref("MessagingCapability")))),
        ["MessagingCapability"] = Object(("id", String()), ("implementation", Integer()),
            ("policy", Ref("MessagingCondition")), ("applicationGrant", Ref("MessagingCondition")),
            ("conversation", Ref("MessagingCondition")), ("actor", Ref("MessagingCondition"))),
        ["MessagingCondition"] = Object(("state", Integer()), ("reasonCode", String())),
        ["ManagedValidationResult"] = Object(("code", Integer()), ("errors", Array(new JsonObject { ["type"] = "object" }))),
        ["ManagedOperationResult"] = Object(("code", Integer()), ("replayed", Boolean()), ("receipt", new JsonObject { ["type"] = "object" })),
        ["ManagedCancellationResult"] = Object(("code", Integer()), ("state", Integer())),
        ["ConfigurationReadResult"] = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "Core ConfigurationReadResult；秘密只以 SecretMetadata 出现，不包含值。",
            ["additionalProperties"] = true
        },
        ["ConfigurationSaveResult"] = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "Core ConfigurationSaveResult；version/conflict/receipt 均由存储事务产生。",
            ["additionalProperties"] = true
        },
        ["ConfigurationFindResult"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
        ["ZbaTaskSubmission"] = RequiredObject(
            new[] { "sourceKey", "sessionId", "prompt", "target", "timeoutSeconds" },
            ("sourceKey", String()), ("sessionId", String()), ("prompt", String()),
            ("target", String()), ("timeoutSeconds", Integer()),
            // #136：可选的任务级工具作用域（只能收窄）；刻意不进 required，缺省行为不变。
            ("toolScope", Array(String()))),
        ["ZbaTaskAccepted"] = Object(("id", String()), ("state", Integer()), ("acceptedAt", String())),
        ["ZbaTaskSummary"] = Object(("id", String()), ("state", Integer()), ("target", String()),
            ("sessionId", String()), ("createdAt", String()), ("updatedAt", String()),
            ("durationMs", Integer()), ("toolCalls", Integer()), ("errorCode", NullableString()),
            ("cancellationRequested", Boolean())),
        ["ZbaTaskResult"] = Object(("id", String()), ("state", Integer()), ("updatedAt", String()),
            ("available", Boolean()), ("reasonCode", NullableString()), ("summary", NullableString()),
            ("summaryTruncated", Boolean()), ("summaryChars", Integer()), ("toolCalls", Integer()),
            ("durationMs", Integer()), ("errorCode", NullableString())),
        ["ZbaTaskPage"] = Object(("items", Array(Ref("ZbaTaskSummary"))), ("nextCursor", NullableString())),
        ["ZbaTaskFindRequest"] = RequiredObject(new[] { "key" }, ("key", String())),
        ["ZbaTaskFindResult"] = Object(("code", String()), ("instanceId", String()),
            ("task", Ref("ZbaTaskSummary")), ("taskId", NullableString()), ("acceptedAt", NullableString())),
        ["ZbaTaskCancelResult"] = Object(("state", Integer()), ("cancellationRequested", Boolean()), ("outcome", String())),
        ["ZbaApprovalSummary"] = Object(("id", String()), ("toolId", String()), ("summary", String()),
            ("session", String()), ("expiresAt", String()), ("policyVersion", Integer()),
            ("granularity", NullableString()), ("sessionId", NullableString()),
            ("suspensionId", NullableString()), ("parentSessionId", NullableString())),
        ["ZbaApprovalSummaryList"] = new JsonObject
        {
            ["type"] = "array",
            ["items"] = Ref("ZbaApprovalSummary")
        },
        ["ZbaApprovalDecision"] = RequiredObject(new[] { "approve" }, ("approve", Boolean())),
        ["ZbaApprovalDecisionResult"] = Object(("ok", Boolean()), ("decision", String()), ("reasonCode", String())),
        ["ZbaEvent"] = Object(("sequence", Integer()), ("type", String()), ("at", String()),
            ("taskId", NullableString()), ("state", NullableString()), ("version", NullableString()),
            ("reasonCode", NullableString())),
        ["ZbaEventPage"] = Object(("items", Array(Ref("ZbaEvent"))), ("nextSequence", Integer()),
            ("resyncRequired", Boolean()), ("generatedAt", String())),
        ["ZbaTraceNode"] = Object(("kind", String()), ("status", String()), ("durationMs", Integer()),
            ("toolId", NullableString()), ("reasonCode", NullableString()), ("count", NullableInteger())),
        ["ZbaTraceSummary"] = Object(("runId", String()), ("outcome", String()), ("startedAt", String()),
            ("totalMs", Integer()), ("promptTokens", Integer()), ("completionTokens", Integer()),
            ("fallbackHops", Integer()), ("cachedPromptTokens", NullableInteger()),
            ("cacheWriteTokens", NullableInteger()), ("cacheUsageUnknown", Boolean()),
            ("nodes", Array(Ref("ZbaTraceNode")))),
        ["ZbaTraceCacheUsage"] = Object(("doneTurns", Integer()), ("activeTurns", Integer()),
            ("capacity", Integer()), ("cachedPromptTokens", Integer()), ("cacheWriteTokens", Integer()),
            ("cacheUnknownTurns", Integer())),
        ["ZbaTracePage"] = Object(("items", Array(Ref("ZbaTraceSummary"))), ("cache", Ref("ZbaTraceCacheUsage"))),
        // 插件市场：manifest 是宿主的强类型契约，这里只表达形状（additionalProperties 允许其内部字段演进）。
        ["PluginManifest"] = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "PluginPackageManifest；由宿主校验，未列出的内部字段按 manifest 契约解释。",
            ["required"] = new JsonArray("id", "version"),
            ["properties"] = new JsonObject { ["id"] = String(), ["version"] = String() },
            ["additionalProperties"] = true
        },
        ["PluginSettingDefinition"] = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "PluginSettingDefinition；秘密项只声明存在，不回显值。",
            ["additionalProperties"] = true
        },
        ["ZbaPluginCatalogEntry"] = Object(("manifest", Ref("PluginManifest")),
            ("installedVersion", NullableString()), ("enabled", Boolean()), ("status", String()),
            ("restartRequired", Boolean()), ("name", NullableString()), ("summary", NullableString()),
            ("category", NullableString()), ("metadata", Ref("ZbaPluginMetadata"))),
        ["ZbaPluginCatalog"] = Object(("revision", String()), ("source", String()), ("trustNotice", String()),
            ("categories", Array(String())), ("plugins", Array(Ref("ZbaPluginCatalogEntry"))),
            ("builtinPlugins", Array(Ref("ZbaBuiltinPlugin"))), ("metadataNotice", NullableString()),
            ("metadataFailures", Array(Ref("PluginPackageMetadataFailure")))),
        ["ZbaInstalledPlugins"] = Object(("revision", String()),
            ("plugins", Array(Ref("ZbaPluginCatalogEntry"))), ("builtinPlugins", Array(Ref("ZbaBuiltinPlugin"))),
            ("metadataFailures", Array(Ref("PluginPackageMetadataFailure")))),
        ["PluginPackageMetadataFailure"] = RequiredObject(["id", "code", "fingerprint"],
            ("id", String()), ("code", String()), ("fingerprint", String())),
        ["ZbaBuiltinPlugin"] = RequiredObject(["pluginId", "version", "enabled", "metadata"],
            ("pluginId", String()), ("version", String()), ("enabled", Boolean()), ("metadata", Ref("ZbaPluginMetadata"))),
        ["ZbaPluginMetadata"] = PluginMetadataSchema(),
        ["ZbaPluginReview"] = PluginReviewSchema(),
        ["ZbaPluginSourceResolveRequest"] = RequiredObject(new[] { "sourceUrl" }, ("sourceUrl", String())),
        ["ZbaPluginSourceResolution"] = Object(("manifest", Ref("PluginManifest")), ("trustNotice", String())),
        ["ZbaPluginMutationRequest"] = RequiredObject(
            new[] { "manifest", "expectedRevision", "idempotencyKey", "trustAcknowledged" },
            ("manifest", Ref("PluginManifest")), ("expectedRevision", String()),
            ("idempotencyKey", String()), ("trustAcknowledged", Boolean())),
        ["ZbaPluginUninstallRequest"] = RequiredObject(
            new[] { "expectedRevision", "idempotencyKey" },
            ("expectedRevision", String()), ("idempotencyKey", String())),
        ["ZbaPluginOperation"] = Object(("id", String()), ("pluginId", String()), ("kind", String()),
            ("status", String()), ("restartRequired", Boolean()), ("errorCode", NullableString())),
        ["ZbaPluginOperationResult"] = Object(("operation", Ref("ZbaPluginOperation")), ("revision", String())),
        ["ZbaPluginSettingEdit"] = RequiredObject(new[] { "key", "kind" },
            ("key", String()), ("kind", Integer()), ("value", NullableString())),
        ["ZbaPluginSettingsSaveRequest"] = RequiredObject(
            new[] { "expectedRevision", "idempotencyKey", "edits" },
            ("expectedRevision", String()), ("idempotencyKey", String()),
            ("edits", Array(Ref("ZbaPluginSettingEdit")))),
        ["ZbaPluginSettings"] = Object(("revision", String()),
            ("schema", Array(Ref("PluginSettingDefinition"))),
            ("values", new JsonObject { ["type"] = "object", ["additionalProperties"] = String() }),
            ("configuredSecrets", new JsonObject { ["type"] = "object", ["additionalProperties"] = Boolean() }),
            ("restartRequired", Boolean())),
        ["ZbaOperationFindRequest"] = RequiredObject(new[] { "owner", "idempotencyKey" }, ("owner", String()), ("idempotencyKey", String())),
        ["ZbaOperationFindResult"] = RequiredObject(new[] { "found", "receipt", "details" }, ("found", Boolean()),
            ("receipt", new JsonObject { ["anyOf"] = new JsonArray(Ref("OperationRecoveryReceipt"), new JsonObject { ["type"] = "null" }) }), ("details", String())),
        ["OperationRecoveryReceipt"] = Object(("formatVersion", Integer()), ("owner", String()), ("scopeDigest", String()),
            ("keyDigest", String()), ("requestDigest", String()), ("contract", String()), ("contractVersion", String()),
            ("generation", NullableString()), ("state", String()), ("provenance", String())),
        ["ZbaProviderModels"] = Object(("models", Array(String())), ("errorCode", NullableString())),
        ["OpenApiDocument"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true }
    };

    private static JsonObject Object(params (string Name, JsonObject Schema)[] properties)
        => new()
        {
            ["type"] = "object",
            ["properties"] = Properties(properties)
        };

    private static JsonObject RequiredObject(string[] required, params (string Name, JsonObject Schema)[] properties)
    {
        var schema = Object(properties);
        schema["required"] = new JsonArray(required.Select(name => (JsonNode)JsonValue.Create(name)!).ToArray());
        return schema;
    }

    private static JsonObject Properties(params (string Name, JsonObject Schema)[] properties)
    {
        var result = new JsonObject();
        foreach (var (name, schema) in properties) result[name] = schema;
        return result;
    }

    private static JsonObject String() => new() { ["type"] = "string" };

    private static JsonObject NullableString() => new() { ["type"] = new JsonArray("string", "null") };

    private static JsonObject Integer() => new() { ["type"] = "integer" };

    private static JsonObject NullableInteger() => new() { ["type"] = new JsonArray("integer", "null") };

    private static JsonObject Boolean() => new() { ["type"] = "boolean" };

    private static JsonObject Array(JsonObject items) => new() { ["type"] = "array", ["items"] = items };

    [GeneratedRegex(@"\{([A-Za-z][A-Za-z0-9]*)\}")]
    private static partial Regex ParameterPattern();
}
