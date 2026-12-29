using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using GhostDisplay.Core.Native;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace GhostDisplay.Core.Services;

internal sealed class D3D11CursorRenderer : IDisposable
{
    private const uint D3dCompileOptimizationLevel3 = 1u << 15;

    private const string VertexShaderHlsl = """
        cbuffer CursorCB : register(b0)
        {
            float4 RectNdc;
        };

        struct VSOut
        {
            float4 Pos : SV_Position;
            float2 Tex : TEXCOORD0;
        };

        VSOut main(uint vid : SV_VertexID)
        {
            float2 uv = float2(vid & 1, (vid >> 1) & 1);
            VSOut o;
            o.Pos = float4(RectNdc.x + uv.x * RectNdc.z, RectNdc.y - uv.y * RectNdc.w, 0.0f, 1.0f);
            o.Tex = uv;
            return o;
        }
        """;

    private const string PixelShaderHlsl = """
        Texture2D CursorTex : register(t0);
        SamplerState CursorSamp : register(s0);

        float4 main(float4 pos : SV_Position, float2 tex : TEXCOORD0) : SV_Target
        {
            return CursorTex.Sample(CursorSamp, tex);
        }
        """;

    private static string _lastCompileError = "";
    private static readonly Lazy<(byte[] Vs, byte[] Ps)?> CompiledShaders = new(CompileAllShaders);

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _ctx;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11Buffer _cb;
    private readonly ID3D11BlendState _blendState;
    private readonly ID3D11RasterizerState _rasterizer;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11RenderTargetView[] _rtvSlot = new ID3D11RenderTargetView[1];
    private readonly ID3D11Buffer[] _cbSlot = new ID3D11Buffer[1];
    private readonly ID3D11ShaderResourceView[] _srvSlot = new ID3D11ShaderResourceView[1];
    private readonly ID3D11SamplerState[] _sampSlot = new ID3D11SamplerState[1];
    private readonly Viewport[] _vpSlot = new Viewport[1];
    private readonly Dictionary<IntPtr, ID3D11RenderTargetView> _rtvCache = new(4);

    private ID3D11Texture2D? _cursorTex;
    private ID3D11ShaderResourceView? _cursorSrv;
    private int _cursorW;
    private int _cursorH;
    private bool _pipelineBound;
    private bool _srvDirty;
    private int _lastViewportW;
    private int _lastViewportH;
    private bool _disposed;

    public bool IsReady => !_disposed && _cursorSrv != null;

    private unsafe D3D11CursorRenderer(
        ID3D11Device device,
        ID3D11DeviceContext ctx,
        byte[] vsBytecode,
        byte[] psBytecode)
    {
        _device = device;
        _ctx = ctx;

        fixed (byte* pVs = vsBytecode)
        {
            _vs = _device.CreateVertexShader(pVs, (nuint)vsBytecode.Length);
        }

        fixed (byte* pPs = psBytecode)
        {
            _ps = _device.CreatePixelShader(pPs, (nuint)psBytecode.Length);
        }

        _cb = _device.CreateBuffer(new BufferDescription(
            16u,
            BindFlags.ConstantBuffer,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            ResourceOptionFlags.None,
            0u));
        _cbSlot[0] = _cb;

        var blendDesc = new BlendDescription();
        blendDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.One,
            DestinationBlend = Blend.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.InverseSourceAlpha,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All
        };
        _blendState = _device.CreateBlendState(blendDesc);

        _rasterizer = _device.CreateRasterizerState(RasterizerDescription.CullNone);
        _sampler = _device.CreateSamplerState(new SamplerDescription(
            Filter.MinMagMipPoint,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp,
            0f,
            1u,
            ComparisonFunction.Never,
            0f,
            float.MaxValue));
        _sampSlot[0] = _sampler;
    }

    public static void WarmUpShaders()
    {
        try { _ = CompiledShaders.Value; } catch { }
    }

    public static D3D11CursorRenderer? TryCreate(ID3D11Device device, ID3D11DeviceContext ctx, CursorCompositor initialCursor)
    {
        var shaders = CompiledShaders.Value;
        if (shaders == null)
        {
            AppLogger.Warn("Mirror", $"D3D11 cursor shader unavailable, falling back to D2D ({_lastCompileError})");
            return null;
        }

        D3D11CursorRenderer? renderer = null;
        try
        {
            renderer = new D3D11CursorRenderer(device, ctx, shaders.Value.Vs, shaders.Value.Ps);
            renderer.UpdateCursorShape(initialCursor);
            return renderer;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Mirror", "D3D11 cursor renderer init failed, falling back to D2D", ex);
            renderer?.Dispose();
            return null;
        }
    }

    internal static bool SelfTestCompileAndCreate(ID3D11Device device, ID3D11DeviceContext ctx, out string error)
    {
        var shaders = CompiledShaders.Value;
        if (shaders == null)
        {
            error = string.IsNullOrEmpty(_lastCompileError) ? "Unknown shader compile error." : _lastCompileError;
            return false;
        }

        try
        {
            var cursor = new CursorCompositor();
            using var renderer = new D3D11CursorRenderer(device, ctx, shaders.Value.Vs, shaders.Value.Ps);
            renderer.UpdateCursorShape(cursor);
            if (!renderer.IsReady)
            {
                error = "Cursor SRV was not initialized.";
                return false;
            }

            var rtDesc = new Texture2DDescription
            {
                Width = 64u,
                Height = 64u,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget
            };
            using var rtTex = device.CreateTexture2D(rtDesc);
            renderer.DrawCursor(rtTex, 64, 64, 16f, 16f, cursor.Width, cursor.Height);
            renderer.DrawCursor(rtTex, 64, 64, 20f, 20f, cursor.Width, cursor.Height);
            renderer.ClearBackBufferCache();

            var stageDesc = rtDesc;
            stageDesc.Usage = ResourceUsage.Staging;
            stageDesc.BindFlags = BindFlags.None;
            stageDesc.CPUAccessFlags = CpuAccessFlags.Read;
            using var stageTex = device.CreateTexture2D(stageDesc);
            ctx.CopyResource(stageTex, rtTex);

            int nonZeroPixels = 0;
            var mapped = ctx.Map(stageTex, 0u, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                for (int y = 0; y < 64; y++)
                {
                    IntPtr row = IntPtr.Add(mapped.DataPointer, checked((int)(y * mapped.RowPitch)));
                    for (int x = 0; x < 64; x++)
                    {
                        if (Marshal.ReadInt32(row, x * 4) != 0)
                            nonZeroPixels++;
                    }
                }
            }
            finally
            {
                ctx.Unmap(stageTex, 0u);
            }

            if (nonZeroPixels < 20)
            {
                error = $"Cursor shader readback produced only {nonZeroPixels} non-zero pixels.";
                return false;
            }

            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public unsafe void UpdateCursorShape(CursorCompositor cursor)
    {
        if (_disposed) return;

        int w = cursor.Width;
        int h = cursor.Height;
        byte[] data = cursor.PremultipliedBgra;
        if (w <= 0 || h <= 0 || data.Length < w * h * 4)
            return;

        if (_cursorTex == null || _cursorSrv == null || _cursorW != w || _cursorH != h)
        {
            _srvSlot[0] = null!;
            _cursorSrv?.Dispose();
            _cursorSrv = null;
            _cursorTex?.Dispose();
            _cursorTex = null;

            _cursorTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource
            });
            _cursorSrv = _device.CreateShaderResourceView(_cursorTex);
            _srvSlot[0] = _cursorSrv;
            _srvDirty = true;
            _cursorW = w;
            _cursorH = h;
        }

        fixed (byte* pData = data)
        {
            _ctx.UpdateSubresource(_cursorTex, 0, null, (IntPtr)pData, (uint)(w * 4), 0);
        }
    }

    public void InvalidatePipelineState()
    {
        _pipelineBound = false;
        _lastViewportW = 0;
        _lastViewportH = 0;
    }

    public void ClearBackBufferCache()
    {
        foreach (var rtv in _rtvCache.Values)
        {
            try { rtv.Dispose(); } catch { }
        }
        _rtvCache.Clear();
        InvalidatePipelineState();
    }

    public void DrawCursor(
        ID3D11Texture2D backBuffer,
        int dstW,
        int dstH,
        float dx,
        float dy,
        float cw,
        float ch)
    {
        if (_disposed || _cursorSrv == null || dstW <= 0 || dstH <= 0 || cw <= 0f || ch <= 0f)
            return;

        IntPtr bbPtr = backBuffer.NativePointer;
        if (!_rtvCache.TryGetValue(bbPtr, out var rtv))
        {
            if (_rtvCache.Count >= 8)
                ClearBackBufferCache();
            rtv = _device.CreateRenderTargetView(backBuffer);
            _rtvCache[bbPtr] = rtv;
        }
        _rtvSlot[0] = rtv;
        _srvSlot[0] = _cursorSrv;

        var rectNdc = new Vector4(
            (dx / dstW) * 2f - 1f,
            1f - (dy / dstH) * 2f,
            (cw / dstW) * 2f,
            (ch / dstH) * 2f);
        _ctx.UpdateSubresource(in rectNdc, _cb);

        _ctx.OMSetRenderTargets(1u, _rtvSlot, null);

        if (!_pipelineBound)
        {
            _ctx.OMSetDepthStencilState(null, 0);
            _ctx.RSSetState(_rasterizer);
            _ctx.OMSetBlendState(_blendState);
            _ctx.IASetInputLayout(null);
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);

            _ctx.VSSetShader(_vs);
            _ctx.VSSetConstantBuffers(0u, 1u, _cbSlot);

            _ctx.PSSetShader(_ps);
            _ctx.PSSetShaderResources(0u, 1u, _srvSlot);
            _ctx.PSSetSamplers(0u, 1u, _sampSlot);
            _pipelineBound = true;
            _srvDirty = false;
        }
        else if (_srvDirty)
        {
            _ctx.PSSetShaderResources(0u, 1u, _srvSlot);
            _srvDirty = false;
        }

        if (_lastViewportW != dstW || _lastViewportH != dstH)
        {
            _vpSlot[0] = new Viewport(0f, 0f, dstW, dstH);
            _ctx.RSSetViewports(1u, _vpSlot);
            _lastViewportW = dstW;
            _lastViewportH = dstH;
        }

        _ctx.Draw(4u, 0u);
        _ctx.UnsetRenderTargets();
        _rtvSlot[0] = null!;
    }

    private static (byte[] Vs, byte[] Ps)? CompileAllShaders()
    {
        byte[]? vs = CompileHlsl(VertexShaderHlsl, "main", "vs_4_0", out string vsErr);
        if (vs == null)
        {
            _lastCompileError = $"VS: {vsErr}";
            return null;
        }

        byte[]? ps = CompileHlsl(PixelShaderHlsl, "main", "ps_4_0", out string psErr);
        if (ps == null)
        {
            _lastCompileError = $"PS: {psErr}";
            return null;
        }

        _lastCompileError = "";
        return (vs, ps);
    }

    private static unsafe byte[]? CompileHlsl(string source, string entry, string target, out string error)
    {
        byte[] srcBytes = Encoding.ASCII.GetBytes(source);
        IntPtr codeBlob = IntPtr.Zero;
        IntPtr errBlob = IntPtr.Zero;

        try
        {
            int hr;
            fixed (byte* pSrc = srcBytes)
            {
                hr = Win32Native.D3DCompile(
                    (IntPtr)pSrc,
                    (UIntPtr)srcBytes.Length,
                    "CursorShader.hlsl",
                    IntPtr.Zero,
                    IntPtr.Zero,
                    entry,
                    target,
                    D3dCompileOptimizationLevel3,
                    0u,
                    out codeBlob,
                    out errBlob);
            }

            if (hr < 0 || codeBlob == IntPtr.Zero)
            {
                error = ReadBlobText(errBlob);
                if (string.IsNullOrWhiteSpace(error))
                    error = $"hr=0x{hr:X8}";
                return null;
            }

            IntPtr* vtbl = *(IntPtr**)codeBlob;
            var getBufPtr = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)vtbl[3];
            var getBufSize = (delegate* unmanaged[Stdcall]<IntPtr, UIntPtr>)vtbl[4];
            IntPtr ptr = getBufPtr(codeBlob);
            int size = checked((int)(ulong)getBufSize(codeBlob));
            if (ptr == IntPtr.Zero || size <= 0)
            {
                error = "Empty compiled shader blob.";
                return null;
            }

            byte[] bytecode = new byte[size];
            Marshal.Copy(ptr, bytecode, 0, size);
            error = "";
            return bytecode;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
        finally
        {
            if (errBlob != IntPtr.Zero) Marshal.Release(errBlob);
            if (codeBlob != IntPtr.Zero) Marshal.Release(codeBlob);
        }
    }

    private static unsafe string ReadBlobText(IntPtr blob)
    {
        if (blob == IntPtr.Zero) return "";
        try
        {
            IntPtr* vtbl = *(IntPtr**)blob;
            var getBufPtr = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)vtbl[3];
            var getBufSize = (delegate* unmanaged[Stdcall]<IntPtr, UIntPtr>)vtbl[4];
            IntPtr ptr = getBufPtr(blob);
            int size = (int)Math.Min(4096UL, (ulong)getBufSize(blob));
            if (ptr == IntPtr.Zero || size <= 0) return "";
            return Marshal.PtrToStringAnsi(ptr, size) ?? "";
        }
        catch
        {
            return "";
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Array.Clear(_rtvSlot);
        Array.Clear(_cbSlot);
        Array.Clear(_srvSlot);
        Array.Clear(_sampSlot);
        ClearBackBufferCache();
        _cursorSrv?.Dispose(); _cursorSrv = null;
        _cursorTex?.Dispose(); _cursorTex = null;
        _sampler.Dispose();
        _rasterizer.Dispose();
        _blendState.Dispose();
        _cb.Dispose();
        _ps.Dispose();
        _vs.Dispose();
    }
}
