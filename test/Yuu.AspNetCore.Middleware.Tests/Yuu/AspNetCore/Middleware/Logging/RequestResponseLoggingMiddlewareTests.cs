using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;
using Yuu.AspNetCore.Middleware.Logging;
using Yuu.AspNetCore.Middleware.Logging.Options;
using Yuu.Environment.Provider;

namespace Yuu.AspNetCore.Middleware.Logging.Tests;

/// <summary>
/// <see cref="RequestResponseLoggingMiddleware"/> 降噪改版的行為測試:
/// 等級矩陣/慢請求升級、body 雙重閘門(設定 × local 環境,fail-safe)、
/// 摘要模式不做 response 緩衝、SSE 完全跳過、複合敏感鍵遮蔽、截斷。
/// 測試用的假密碼/假金鑰皆為 dummy 值,斷言失敗輸出不含真 secret。
/// </summary>
public class RequestResponseLoggingMiddlewareTests
{
    /// <summary>
    /// 複合驗證碼鍵在請求與回應記錄中遮蔽，實際傳輸內容保持原樣。
    /// </summary>
    [Theory]
    [InlineData("verificationCode", false)]
    [InlineData("VERIFICATIONCODE", false)]
    [InlineData("smsCode", false)]
    [InlineData("twoFactorCode", false)]
    [InlineData("recoveryCode", false)]
    [InlineData("code_verifier", false)]
    [InlineData("Input.Code", true)]
    [InlineData("Input.TwoFactorCode", true)]
    [InlineData("Input.RecoveryCode", true)]
    [InlineData("Input.RecoveryCodes[0]", true)]
    [InlineData("Input%2ERecoveryCodes%5B0%5D", true)]
    [InlineData("Users[0].Input.cOdE[12]", true)]
    [InlineData("Input.RootPassword[0]", true)]
    public async Task Compound_verification_keys_are_masked_Async(string key, bool form)
    {
        var body = form ? $"{key}=123456" : $"{{\"{key}\":\"123456\"}}";
        var context = CreateContext(requestBody: body);
        context.Request.ContentType = form ? "application/x-www-form-urlencoded" : "application/json";
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body, leaveOpen: true);
            (await reader.ReadToEndAsync()).ShouldBe(body);
            ctx.Response.ContentType = ctx.Request.ContentType;
            await ctx.Response.WriteAsync(body);
        }, logger, new RequestResponseLoggingOptions
        {
            LogBodies = true,
        }, isLocal: true);

        await middleware.InvokeAsync(context);

        context.Response.Body.Position = 0;
        (await new StreamReader(context.Response.Body).ReadToEndAsync()).ShouldBe(body);
        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldNotContain("123456");
        message.ShouldContain(form ? $"{key}=***" : $"\"{key}\": \"***\"");
    }

    /// <summary>
    /// code 不採廣泛字根匹配，業務代碼與 JSON error.code 保留診斷用途。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Business_code_keys_are_preserved_Async(bool form)
    {
        var body = form
            ? "Input.regionCode=TW&Input.currencyCode=TWD&Input.productCode[0]=SKU-001"
            : """{"regionCode":"TW","currencyCode":"TWD","productCode":"SKU-001","error":{"code":"App:001"}}""";
        var context = CreateContext(requestBody: body);
        context.Request.ContentType = form ? "application/x-www-form-urlencoded" : "application/json";
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(async ctx =>
        {
            ctx.Response.ContentType = ctx.Request.ContentType;
            await ctx.Response.WriteAsync(body);
        }, logger, new RequestResponseLoggingOptions
        {
            LogBodies = true,
        }, isLocal: true);

        await middleware.InvokeAsync(context);

        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldContain("TW");
        message.ShouldContain("TWD");
        message.ShouldContain("SKU-001");
        message.ShouldNotContain("***");
        if (!form)
        {
            message.ShouldContain("App:001");
        }
    }

    /// <summary>
    /// 下游寫到一半失敗時丟棄緩衝，保留外層錯誤處理改寫回應的機會。
    /// </summary>
    [Fact]
    public async Task Partial_response_is_discarded_when_downstream_throws_Async()
    {
        var context = CreateContext();
        var original = context.Response.Body;
        var expected = new InvalidOperationException("serialization failed");
        var middleware = CreateMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"partial\":");
            throw expected;
        }, new CapturingLogger(), new RequestResponseLoggingOptions
        {
            LogBodies = true,
        }, isLocal: true);

        var actual = await Should.ThrowAsync<InvalidOperationException>(() => middleware.InvokeAsync(context));

        actual.ShouldBeSameAs(expected);
        context.Response.Body.ShouldBeSameAs(original);
        original.Length.ShouldBe(0);
        context.Response.HasStarted.ShouldBeFalse();
    }

    /// <summary>
    /// 記錄讀取失敗後下游仍可讀取原始請求；真正的請求取消保留取消語意。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_read_failure_preserves_payload_or_cancellation_Async(bool canceled)
    {
        var context = CreateContext(requestBody: "{}");
        context.Request.Body = new FailingReadStream();
        using var cancellation = new CancellationTokenSource();
        if (canceled)
        {
            cancellation.Cancel();
            context.RequestAborted = cancellation.Token;
        }

        var calls = 0;
        var middleware = CreateMiddleware(async ctx =>
        {
            calls++;
            using var reader = new StreamReader(ctx.Request.Body, leaveOpen: true);
            (await reader.ReadToEndAsync()).ShouldBe("{}");
            ctx.Response.StatusCode = 204;
        }, new CapturingLogger(), new RequestResponseLoggingOptions
        {
            LogBodies = true,
        }, isLocal: true);

        if (canceled)
        {
            await Should.ThrowAsync<OperationCanceledException>(() => middleware.InvokeAsync(context));
            calls.ShouldBe(0);
        }
        else
        {
            await middleware.InvokeAsync(context);
            calls.ShouldBe(1);
            context.Response.StatusCode.ShouldBe(204);
        }
    }

    private sealed class FailingReadStream : MemoryStream
    {
        private bool _failed;

        public FailingReadStream() : base(Encoding.UTF8.GetBytes("{}"))
        {
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_failed)
            {
                _failed = true;
                Position = 1;
                throw new OperationCanceledException();
            }

            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    /// <summary>
    /// JSON 解析或寫回失敗時省略整份內容，空回應與原始 payload 均不得被記錄流程改變。
    /// </summary>
    [Theory]
    [InlineData("{\"name\":\"\\uD800\"}", false)]
    [InlineData("{\"\\uD800\":1}", false)]
    [InlineData("{\"code\":\"123456\",}", false)]
    [InlineData("{\"name\":\"\\uD800\"}", true)]
    [InlineData("{\"\\uD800\":1}", true)]
    [InlineData("{\"code\":\"123456\",}", true)]
    public async Task Invalid_json_is_omitted_without_changing_response_Async(string body, bool echo)
    {
        var logger = new CapturingLogger();
        var context = CreateContext(requestBody: body);
        var original = context.Response.Body;
        var middleware = CreateMiddleware(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body, leaveOpen: true);
            (await reader.ReadToEndAsync()).ShouldBe(body);
            ctx.Response.StatusCode = echo ? 202 : 204;
            ctx.Response.Headers["X-Test"] = "unchanged";
            ctx.Response.ContentType = "application/json";
            if (echo)
            {
                await ctx.Response.WriteAsync(body);
            }
        }, logger, new RequestResponseLoggingOptions
        {
            LogBodies = true,
        }, isLocal: true);

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.ShouldBe(echo ? 202 : 204);
        context.Response.Headers["X-Test"].ToString().ShouldBe("unchanged");
        context.Response.Body.ShouldBeSameAs(original);
        original.Position = 0;
        (await new StreamReader(original).ReadToEndAsync()).ShouldBe(echo ? body : string.Empty);
        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldContain("(body omitted: sanitize failed)");
        message.ShouldNotContain("123456");
        message.ShouldNotContain("\\uD800");
    }

    /// <summary>
    /// logger 本身的失敗不得改變成功回應，也不得覆蓋下游的原始例外。
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task Logger_failure_does_not_change_pipeline_outcome_Async(bool bodies, bool enabledFailure, bool downstreamFailure)
    {
        var logger = new CapturingLogger
        {
            FailIsEnabled = enabledFailure,
            FailLog = !enabledFailure,
        };
        var expected = new InvalidOperationException("downstream");
        var context = CreateContext(requestBody: "{}");
        var original = context.Response.Body;
        var calls = 0;
        var middleware = CreateMiddleware(async ctx =>
        {
            calls++;
            if (downstreamFailure)
            {
                throw expected;
            }

            ctx.Response.StatusCode = 202;
            ctx.Response.Headers["X-Test"] = "unchanged";
            await ctx.Response.WriteAsync("response-marker");
        }, logger, new RequestResponseLoggingOptions
        {
            LogBodies = bodies,
        }, isLocal: true);

        if (downstreamFailure)
        {
            (await Should.ThrowAsync<InvalidOperationException>(() => middleware.InvokeAsync(context))).ShouldBeSameAs(expected);
        }
        else
        {
            await middleware.InvokeAsync(context);
            context.Response.StatusCode.ShouldBe(202);
            context.Response.Headers["X-Test"].ToString().ShouldBe("unchanged");
            original.Position = 0;
            (await new StreamReader(original).ReadToEndAsync()).ShouldBe("response-marker");
        }

        calls.ShouldBe(1);
        context.Response.Body.ShouldBeSameAs(original);
    }

    /// <summary>
    /// 敏感欄位不論值型別都整欄遮蔽，額外設定也以不分大小寫的精確鍵名比對。
    /// </summary>
    [Theory]
    [InlineData("Codes", "[\"dummy-hidden\"]")]
    [InlineData("SharedKey", "{\"value\":\"dummy-hidden\"}")]
    [InlineData("RedeemCode", "123456")]
    [InlineData("otp", "true")]
    [InlineData("mfaToken", "null")]
    [InlineData("AuthenticatorUri", "\"dummy-hidden\"")]
    [InlineData("privateField", "{\"value\":\"dummy-hidden\"}")]
    public async Task Sensitive_field_is_replaced_with_one_mask_Async(string field, string value)
    {
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(
            async ctx =>
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("{\"" + field + "\":" + value + "}");
            },
            logger,
            new RequestResponseLoggingOptions
            {
                LogBodies = true,
                AdditionalSensitiveFieldNames = ["PRIVATEFIELD"],
            },
            isLocal: true);

        await middleware.InvokeAsync(CreateContext(requestBody: "{\"" + field + "\":" + value + "}"));

        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.Split("\"" + field + "\": \"***\"").Length.ShouldBe(3);
        message.ShouldNotContain("dummy-hidden");
    }

    /// <summary>
    /// 額外欄位預設為空，form 以精確鍵名遮蔽且完整移除包含空白的值。
    /// </summary>
    [Fact]
    public async Task Additional_form_fields_are_exact_matches_Async()
    {
        new RequestResponseLoggingOptions().AdditionalSensitiveFieldNames.ShouldBeEmpty();
        var logger = new CapturingLogger();
        var context = CreateContext(requestBody: "PrivateField=dummy hidden&PrivateFieldSuffix=keep-me");
        context.Request.ContentType = "application/x-www-form-urlencoded";
        var middleware = CreateMiddleware(
            ctx => Task.CompletedTask,
            logger,
            new RequestResponseLoggingOptions
            {
                LogBodies = true,
                AdditionalSensitiveFieldNames = ["privateField"],
            },
            isLocal: true);

        await middleware.InvokeAsync(context);

        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldContain("PrivateField=***&PrivateFieldSuffix=keep-me");
        message.ShouldNotContain("dummy hidden");
    }

    /// <summary>
    /// 請求與回應共用遮蔽規則，且不改變傳給下游或呼叫端的內容。
    /// </summary>
    [Theory]
    [InlineData("application/json", """{"nested":[{"Code":123456,"Codes":["dummy-hidden"],"SharedKey":{"value":"dummy-hidden"},"RedeemCode":"dummy-hidden","AuthenticatorUri":"dummy-hidden"}],"name":"keep-me"}""")]
    [InlineData("application/json", """[{"recoveryCodes":["dummy-hidden"],"otp":true,"mfaToken":null,"resetToken":42,"accessKey":"dummy-hidden","accessSecret":"dummy-hidden","connectionString":"dummy-hidden","passPhrase":"dummy-hidden","name":"keep-me"}]""")]
    [InlineData("application/x-www-form-urlencoded; charset=utf-8", "Co%64e=dummy-hidden&Codes=dummy-hidden&Codes=dummy-hidden&SharedKey=dummy-hidden&RedeemCode=dummy-hidden&name=keep-me")]
    [InlineData("text/plain", "password=dummy-hidden&name=keep-me")]
    [InlineData("application/json", "{\"password\":\"dummy-hidden\",\"name\":\"keep-me\"")]
    public async Task Bodies_mask_sensitive_values_and_preserve_payloads_Async(string contentType, string body)
    {
        var logger = new CapturingLogger();
        var context = CreateContext(requestBody: body);
        context.Request.ContentType = contentType;
        var middleware = CreateMiddleware(
            async ctx =>
            {
                using var reader = new StreamReader(ctx.Request.Body, leaveOpen: true);
                (await reader.ReadToEndAsync()).ShouldBe(body);
                ctx.Response.ContentType = contentType;
                await ctx.Response.WriteAsync(body);
            },
            logger,
            new RequestResponseLoggingOptions
            {
                LogBodies = true,
            },
            isLocal: true);

        await middleware.InvokeAsync(context);

        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldNotContain("dummy-hidden");
        message.ShouldNotContain("123456");
        if (contentType == "application/json" && !body.EndsWith('}') && !body.EndsWith(']'))
        {
            message.ShouldContain("(body omitted: sanitize failed)");
            message.ShouldNotContain("keep-me");
        }
        else
        {
            message.ShouldContain("keep-me");
            message.ShouldContain("***");
        }

        context.Response.Body.Position = 0;
        using var responseReader = new StreamReader(context.Response.Body);
        (await responseReader.ReadToEndAsync()).ShouldBe(body);
    }

    /// <summary>
    /// 只有直接位於 error 物件內的 code 保留，避免業務錯誤碼失去診斷價值。
    /// </summary>
    [Fact]
    public async Task Error_code_is_preserved_but_other_codes_are_masked_Async()
    {
        var body = """{"Error":{"CODE":"Business:001","details":{"code":"dummy-hidden"},"codes":["dummy-hidden"]},"code":"dummy-hidden","barcode":"keep-me"}""";
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(
            async ctx =>
            {
                ctx.Response.StatusCode = 400;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(body);
            },
            logger,
            new RequestResponseLoggingOptions
            {
                LogBodies = true,
            },
            isLocal: true);

        await middleware.InvokeAsync(CreateContext());

        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldContain("Business:001");
        message.ShouldContain("keep-me");
        message.ShouldNotContain("dummy-hidden");
    }

    /// <summary>
    /// 遮蔽長敏感值後才截斷，尾端非敏感欄位仍應可見。
    /// </summary>
    [Fact]
    public async Task Long_sensitive_value_is_masked_before_truncation_Async()
    {
        var logger = new CapturingLogger();
        var body = "{\"Codes\":[\"" + new string('x', 5000) + "\"],\"name\":\"keep-me\"}";
        var middleware = CreateMiddleware(
            ctx => Task.CompletedTask,
            logger,
            new RequestResponseLoggingOptions
            {
                LogBodies = true,
                MaxBodyLogLength = 100,
            },
            isLocal: true);

        await middleware.InvokeAsync(CreateContext(requestBody: body));

        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldContain("\"Codes\": \"***\"");
        message.ShouldContain("keep-me");
        message.ShouldNotContain("truncated");
        message.ShouldNotContain(new string('x', 10));
    }

    /// <summary>
    /// 攔截輸出的假 logger:收集 (等級, 訊息) 供斷言;IsEnabled 恆真讓等級判定交由斷言驗證。
    /// </summary>
    private sealed class CapturingLogger : ILogger<RequestResponseLoggingMiddleware>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public bool FailIsEnabled { get; init; }
        public bool FailLog { get; init; }

        IDisposable? ILogger.BeginScope<TState>(TState state)
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            if (FailIsEnabled)
            {
                throw new InvalidOperationException("logger enabled failed");
            }

            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (FailLog)
            {
                throw new InvalidOperationException("logger write failed");
            }

            Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static RequestResponseLoggingMiddleware CreateMiddleware(
        RequestDelegate next,
        CapturingLogger logger,
        RequestResponseLoggingOptions? options = null,
        bool isLocal = false)
    {
        var environmentProvider = Substitute.For<IEnvironmentProvider>();
        environmentProvider.IsLocal().Returns(isLocal);
        environmentProvider.EnvName.Returns(isLocal ? "local-dev" : "develop");

        return new RequestResponseLoggingMiddleware(
            next,
            logger,
            environmentProvider,
            Microsoft.Extensions.Options.Options.Create(options ?? new RequestResponseLoggingOptions()));
    }

    private static DefaultHttpContext CreateContext(
        string path = "/api/v1/test",
        string? requestBody = null,
        string? accept = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();

        if (requestBody is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(requestBody);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = "application/json";
        }

        if (accept is not null)
        {
            context.Request.Headers.Accept = accept;
        }

        return context;
    }

    /// <summary>
    /// 等級矩陣:2xx/3xx=Debug、一般 4xx=Information、408/429=Warning、5xx=Error。
    /// </summary>
    [Theory]
    [InlineData(200, LogLevel.Debug)]
    [InlineData(302, LogLevel.Debug)]
    [InlineData(400, LogLevel.Information)]
    [InlineData(404, LogLevel.Information)]
    [InlineData(409, LogLevel.Information)]
    [InlineData(408, LogLevel.Warning)]
    [InlineData(429, LogLevel.Warning)]
    [InlineData(500, LogLevel.Error)]
    [InlineData(503, LogLevel.Error)]
    public async Task Summary_level_matrix(int statusCode, LogLevel expected)
    {
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = statusCode;
                return Task.CompletedTask;
            },
            logger);

        await middleware.InvokeAsync(CreateContext());

        logger.Entries.ShouldHaveSingleItem();
        logger.Entries[0].Level.ShouldBe(expected);
        logger.Entries[0].Message.ShouldContain($"responded {statusCode}");
    }

    /// <summary>
    /// 慢請求升 Warning(門檻設 1ms + 人為延遲保證觸發);5xx 不因慢而降級,仍為 Error。
    /// </summary>
    [Theory]
    [InlineData(200, LogLevel.Warning)]
    [InlineData(500, LogLevel.Error)]
    public async Task Slow_request_escalates_to_warning_but_5xx_stays_error(int statusCode, LogLevel expected)
    {
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(
            async ctx =>
            {
                await Task.Delay(30);
                ctx.Response.StatusCode = statusCode;
            },
            logger,
            new RequestResponseLoggingOptions { SlowRequestThresholdMs = 1 });

        await middleware.InvokeAsync(CreateContext());

        logger.Entries.ShouldHaveSingleItem();
        logger.Entries[0].Level.ShouldBe(expected);
    }

    /// <summary>
    /// 摘要模式(預設):不緩衝 response(管線內看到的 Body 與原始串流同一顆)、訊息不含 body 內容。
    /// </summary>
    [Fact]
    public async Task Summary_mode_does_not_buffer_response_and_omits_bodies()
    {
        var logger = new CapturingLogger();
        Stream? bodySeenByHandler = null;
        var middleware = CreateMiddleware(
            ctx =>
            {
                bodySeenByHandler = ctx.Response.Body;
                return Task.CompletedTask;
            },
            logger,
            isLocal: false);

        var context = CreateContext(requestBody: """{"name":"value-marker"}""");
        var originalBody = context.Response.Body;

        await middleware.InvokeAsync(context);

        bodySeenByHandler.ShouldBeSameAs(originalBody);
        logger.Entries.ShouldHaveSingleItem();
        logger.Entries[0].Message.ShouldNotContain("value-marker");
    }

    /// <summary>
    /// 非 local 環境即使 LogBodies=true 也強制走摘要模式(fail-safe:部署誤設不得洩 body)。
    /// </summary>
    [Fact]
    public async Task Non_local_forces_summary_even_when_log_bodies_enabled()
    {
        var logger = new CapturingLogger();
        Stream? bodySeenByHandler = null;
        var middleware = CreateMiddleware(
            ctx =>
            {
                bodySeenByHandler = ctx.Response.Body;
                return Task.CompletedTask;
            },
            logger,
            new RequestResponseLoggingOptions { LogBodies = true },
            isLocal: false);

        var context = CreateContext(requestBody: """{"name":"value-marker"}""");
        var originalBody = context.Response.Body;

        await middleware.InvokeAsync(context);

        bodySeenByHandler.ShouldBeSameAs(originalBody);
        logger.Entries.ShouldHaveSingleItem();
        logger.Entries[0].Message.ShouldNotContain("value-marker");
    }

    /// <summary>
    /// local + LogBodies=true:記 body(框線格式),response 有做緩衝且內容原樣回寫給呼叫端。
    /// </summary>
    [Fact]
    public async Task Local_with_log_bodies_logs_bodies_and_restores_response()
    {
        var logger = new CapturingLogger();
        Stream? bodySeenByHandler = null;
        var middleware = CreateMiddleware(
            async ctx =>
            {
                bodySeenByHandler = ctx.Response.Body;
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"result":"response-marker"}""");
            },
            logger,
            new RequestResponseLoggingOptions { LogBodies = true },
            isLocal: true);

        var context = CreateContext(requestBody: """{"name":"value-marker"}""");
        var originalBody = context.Response.Body;

        await middleware.InvokeAsync(context);

        // body 模式必須緩衝(管線內是替身串流),結束後原樣回寫到原始串流。
        bodySeenByHandler.ShouldNotBeSameAs(originalBody);
        originalBody.Position = 0;
        (await new StreamReader(originalBody).ReadToEndAsync()).ShouldContain("response-marker");

        logger.Entries.ShouldHaveSingleItem();
        logger.Entries[0].Message.ShouldContain("value-marker");
        logger.Entries[0].Message.ShouldContain("response-marker");
    }

    /// <summary>
    /// SSE(Accept 或 /events 路徑):完全不記錄、不緩衝——緩衝會破壞即時推送。
    /// </summary>
    [Theory]
    [InlineData("/api/v1/vm-provision/jobs/x/events", null)]
    [InlineData("/api/v1/anything", "text/event-stream")]
    public async Task Sse_requests_skip_logging_and_buffering(string path, string? accept)
    {
        var logger = new CapturingLogger();
        Stream? bodySeenByHandler = null;
        var middleware = CreateMiddleware(
            ctx =>
            {
                bodySeenByHandler = ctx.Response.Body;
                return Task.CompletedTask;
            },
            logger,
            new RequestResponseLoggingOptions { LogBodies = true },
            isLocal: true);

        var context = CreateContext(path: path, accept: accept);
        var originalBody = context.Response.Body;

        await middleware.InvokeAsync(context);

        bodySeenByHandler.ShouldBeSameAs(originalBody);
        logger.Entries.ShouldBeEmpty();
    }

    /// <summary>
    /// health/swagger 與 ABP framework API 等基礎設施路徑不記錄:
    /// 前者是高頻探針,後者是前端 bootstrap 固定請求,都不是業務操作訊號。
    /// </summary>
    [Theory]
    [InlineData("/health/ready")]
    [InlineData("/swagger/v1/swagger.json")]
    [InlineData("/api/abp/application-configuration")]
    [InlineData("/API/ABP/application-localization")]
    [InlineData("/")]
    public async Task Infrastructure_paths_are_skipped(string path)
    {
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(ctx => Task.CompletedTask, logger);

        await middleware.InvokeAsync(CreateContext(path: path));

        logger.Entries.ShouldBeEmpty();
    }

    /// <summary>
    /// ABP 排除規則使用 path segment 比對,不得誤傷名稱剛好以 <c>/api/abp</c> 起頭的自訂 API。
    /// </summary>
    [Fact]
    public async Task Abp_like_custom_path_is_not_skipped()
    {
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(ctx => Task.CompletedTask, logger);

        await middleware.InvokeAsync(CreateContext(path: "/api/abp-custom/resource"));

        logger.Entries.ShouldHaveSingleItem();
    }

    /// <summary>
    /// 複合/camelCase 敏感鍵遮蔽:rootPassword/adminPassword/currentPassword/accessSecret/
    /// accessToken/refreshToken/authorization/apiKey/cardNumber 的值一律變 ***
    /// (舊版只匹配裸鍵名,這批全數漏遮——鎖住回歸)。dummy 值,非真 secret。
    /// </summary>
    [Fact]
    public async Task Compound_sensitive_keys_are_masked_in_body_log()
    {
        var logger = new CapturingLogger();
        const string requestBody =
            """
            {"password":"dummy-1","rootPassword":"dummy-2","adminPassword":"dummy-3",
             "currentPassword":"dummy-4","accessSecret":"dummy-5","accessToken":"dummy-6",
             "refreshToken":"dummy-7","authorization":"dummy-8","apiKey":"dummy-9",
             "api_key":"dummy-10","creditCard":"dummy-11","cardNumber":"dummy-12","name":"keep-me"}
            """;
        var middleware = CreateMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = 200;
                return Task.CompletedTask;
            },
            logger,
            new RequestResponseLoggingOptions { LogBodies = true },
            isLocal: true);

        await middleware.InvokeAsync(CreateContext(requestBody: requestBody));

        logger.Entries.ShouldHaveSingleItem();
        var message = logger.Entries[0].Message;
        for (var i = 1; i <= 12; i++)
        {
            message.ShouldNotContain($"dummy-{i}");
        }

        message.ShouldContain("***");
        message.ShouldContain("keep-me"); // 非敏感欄位不誤傷。
    }

    /// <summary>
    /// form-urlencoded 的複合敏感鍵同樣遮蔽。
    /// </summary>
    [Fact]
    public async Task Form_urlencoded_sensitive_keys_are_masked()
    {
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = 200;
                return Task.CompletedTask;
            },
            logger,
            new RequestResponseLoggingOptions { LogBodies = true },
            isLocal: true);

        var context = CreateContext();
        var bytes = Encoding.UTF8.GetBytes("username=alice&rootPassword=dummy-form&client_secret=dummy-cs");
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.ContentType = "application/x-www-form-urlencoded";

        await middleware.InvokeAsync(context);

        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldNotContain("dummy-form");
        message.ShouldNotContain("dummy-cs");
        message.ShouldContain("alice"); // 非敏感欄位不誤傷。
    }

    /// <summary>
    /// 摘要模式的 query fail-safe:只列 key 名集合,任何 query 值(不論敏感與否)都不進 log
    /// ——OAuth code / reset token / signature 常走 query,denylist 遮值必有漏網。
    /// </summary>
    [Fact]
    public async Task Summary_logs_query_keys_but_never_values()
    {
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = 200;
                return Task.CompletedTask;
            },
            logger);

        var context = CreateContext();
        context.Request.QueryString = new QueryString("?token=dummy-qs-1&plain=hello-value");

        await middleware.InvokeAsync(context);

        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldContain("token,plain"); // key 集合保留可觀測性。
        message.ShouldNotContain("dummy-qs-1");
        message.ShouldNotContain("hello-value"); // 非敏感值同樣不輸出(keys only)。
    }

    /// <summary>
    /// body 模式(local)顯示 query 原文,但敏感 key(token/code/signature/…)的值要遮;
    /// 非敏感 key 的值保留除錯價值。
    /// </summary>
    [Fact]
    public async Task Body_mode_masks_sensitive_query_values()
    {
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = 200;
                return Task.CompletedTask;
            },
            logger,
            new RequestResponseLoggingOptions { LogBodies = true },
            isLocal: true);

        var context = CreateContext();
        context.Request.QueryString = new QueryString("?resetToken=dummy-qs-2&code=dummy-qs-3&page=3");

        await middleware.InvokeAsync(context);

        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldNotContain("dummy-qs-2");
        message.ShouldNotContain("dummy-qs-3");
        message.ShouldContain("resetToken=***");
        message.ShouldContain("page=3"); // 非敏感值不誤傷。
    }

    /// <summary>
    /// MaxBodyLogLength 設 0 或負值:請求照常完成、log 照出,只是 body 內容不輸出
    /// (設定錯誤不得在請求中途炸 range 例外)。
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Zero_or_negative_max_body_length_omits_body_without_breaking_request(int maxBodyLogLength)
    {
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = 200;
                return Task.CompletedTask;
            },
            logger,
            new RequestResponseLoggingOptions { LogBodies = true, MaxBodyLogLength = maxBodyLogLength },
            isLocal: true);

        var context = CreateContext(requestBody: """{"name":"value-marker"}""");

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.ShouldBe(200);
        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldNotContain("value-marker");
        message.ShouldContain("body omitted");
    }

    /// <summary>
    /// 超過 MaxBodyLogLength 的 body 被截斷並標註總長。
    /// </summary>
    [Fact]
    public async Task Overlong_body_is_truncated()
    {
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = 200;
                return Task.CompletedTask;
            },
            logger,
            new RequestResponseLoggingOptions { LogBodies = true, MaxBodyLogLength = 16 },
            isLocal: true);

        var context = CreateContext(requestBody: new string('x', 200));
        context.Request.ContentType = "text/plain";
        await middleware.InvokeAsync(context);

        var message = logger.Entries.ShouldHaveSingleItem().Message;
        message.ShouldContain("(truncated, total length: 200)");
        message.ShouldNotContain(new string('x', 32));
    }

    /// <summary>
    /// 摘要模式下管線拋例外:補一筆 500 Error 摘要(保留耗時軌跡)後原樣往外拋,不吞例外。
    /// </summary>
    [Fact]
    public async Task Summary_mode_logs_500_and_rethrows_on_exception()
    {
        var logger = new CapturingLogger();
        var middleware = CreateMiddleware(
            _ => throw new InvalidOperationException("boom"),
            logger);

        await Should.ThrowAsync<InvalidOperationException>(
            () => middleware.InvokeAsync(CreateContext()));

        logger.Entries.ShouldHaveSingleItem();
        logger.Entries[0].Level.ShouldBe(LogLevel.Error);
        logger.Entries[0].Message.ShouldContain("responded 500");
    }
}