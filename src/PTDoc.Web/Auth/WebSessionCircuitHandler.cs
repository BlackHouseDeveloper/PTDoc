using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using PTDoc.Application.Observability;

namespace PTDoc.Web.Auth;

/// <summary>Retains the original local sign-in while Blazor reconnects existing components.</summary>
public sealed class WebSessionCircuitHandler(
    AuthenticationStateProvider authentication,
    WebCircuitSessionState sessionState,
    IOperationMonitor? monitor = null) : CircuitHandler, IDisposable
{
    private bool _disposed;
    private int _disconnected;

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        if (!_disposed && Interlocked.Exchange(ref _disconnected, 1) == 0)
        {
            monitor?.Record(OperationArea.Blazor, OperationSignal.Disconnected);
        }
        return Task.CompletedTask;
    }

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        if (!_disposed && Interlocked.Exchange(ref _disconnected, 0) == 1)
        {
            // Navigation and normal tab closure can also end a disconnected circuit.
            monitor?.Record(OperationArea.Blazor, OperationSignal.ClosedWhileDisconnected);
        }
        return Task.CompletedTask;
    }

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        if (!_disposed)
        {
            if (Interlocked.Exchange(ref _disconnected, 0) == 1)
            {
                monitor?.Record(OperationArea.Blazor, OperationSignal.Reconnected);
            }
            sessionState.NotifyConnectionUp();
        }
        return Task.CompletedTask;
    }

    public override async Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        sessionState.BindCircuit((await authentication.GetAuthenticationStateAsync()).User);
        authentication.AuthenticationStateChanged += OnAuthenticationChanged;
    }

    private void OnAuthenticationChanged(Task<AuthenticationState> state) => _ = ValidateAuthenticationAsync(state);

    private async Task ValidateAuthenticationAsync(Task<AuthenticationState> state)
    {
        try
        {
            var principal = (await state).User;
            if (!_disposed) sessionState.ValidateCircuit(principal);
        }
        catch
        {
            // A failed authentication-state update cannot authorize an existing draft.
            if (!_disposed && sessionState.IsBoundToLocalCircuit) sessionState.End("SessionEnded");
        }
    }

    public void Dispose()
    {
        _disposed = true;
        authentication.AuthenticationStateChanged -= OnAuthenticationChanged;
    }
}
