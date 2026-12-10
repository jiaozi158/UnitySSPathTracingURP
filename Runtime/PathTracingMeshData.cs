using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
#if UNITY_7000_0_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

// Per-mesh geometry and per-instance transform buffers unpacked from raw mesh buffers for BVH hit shading.
//
// Layout:
//   _SSPTMeshVertices         : float4 per vertex        (xyz = object-space position, w = 1)
//   _SSPTMeshNormals          : float4 per vertex        (xyz = object-space normal, w = 0)
//   _SSPTMeshIndices          : uint per index           (relative to that mesh's vertex block)
//   _SSPTMeshRanges           : uint4 per slot           (vertexOffset, indexOffset, vertexCount, indexCount)
//   _SSPTInstanceMesh         : uint per instance        (mesh slot index)
//   _SSPTInstanceNormalMatrix : 4 x float4 per instance  (rows of inverse-transpose objectToWorld)
#if UNITY_7000_0_OR_NEWER
[NoAutoStaticsCleanup]
#endif
public static class PathTracingMeshData
{
    const int k_MaxInstances = 65535;
    const int k_MinVertexCapacity = 4096;
    const int k_MinIndexCapacity = 16384;
    const int k_ThreadGroupSize = 64;
    const int k_MaxGroupsPerDispatch = 65535;
    const int k_MaxElementsPerDispatch = k_ThreadGroupSize * k_MaxGroupsPerDispatch;

    struct Slot
    {
        public int vertexOffset;
        public int indexOffset;
        public int vertexCount;
        public int indexCount;
    }

    struct MeshVertexEntry
    {
        public int offset;
        public int count;
        public bool valid;
    }

    struct PendingVertexCopy
    {
        public GraphicsBuffer posBuf;
        public GraphicsBuffer normBuf;
        public bool normIsSeparateBuffer;
        public int vertexCount;
        public int dstVertexOffset;
        public int posStride;
        public int posOffset;
        public int posFormat;
        public int posDim;
        public int normStride;
        public int normOffset;
        public int normFormat;
        public int normDim;
    }

    struct PendingIndexCopy
    {
        public GraphicsBuffer indexBuf;
        public int indexStart;
        public int indexCount;
        public int baseVertex;
        public int dstIndexOffset;
        public int indexFormat; // 0 = UInt16, 1 = UInt32
    }

    // Geometry cache: survives across collect passes, appended only when a new mesh/submesh appears.
    static readonly List<Slot> s_Slots = new List<Slot>();
    static readonly Dictionary<(EntityId, int), int> s_SlotOf = new Dictionary<(EntityId, int), int>();
    static readonly Dictionary<Mesh, MeshVertexEntry> s_VertexEntryOfMesh = new Dictionary<Mesh, MeshVertexEntry>();
    static readonly List<PendingVertexCopy> s_PendingVertexCopies = new List<PendingVertexCopy>();
    static readonly List<PendingIndexCopy> s_PendingIndexCopies = new List<PendingIndexCopy>();
    static readonly List<Vector4IntDummy> s_RangeScratch = new List<Vector4IntDummy>();

    struct Vector4IntDummy
    {
        public uint x, y, z, w;
    }

    static int s_TotalVertices;
    static int s_TotalIndices;
    static int s_DispatchedVertices;
    static int s_DispatchedIndices;
    static int s_VertexCapacity;
    static int s_IndexCapacity;
    static bool s_RangesDirty = true;
    static bool s_NonRawWarned;

    // Per-instance data, rebuilt every collect.
    static readonly List<int> s_SlotOfInstance = new List<int>();
    static readonly List<Vector4> s_NormalMatrices = new List<Vector4>(); // 4 per instance
    static int s_InstanceCount;
    static bool s_TransformsDirty;

    static ComputeShader s_CopyShader;
    static int s_KernelCopyVertices = -1;
    static int s_KernelCopyIndices = -1;
    static int s_KernelCopyFloat4 = -1;
    static int s_KernelCopyUint = -1;

    static GraphicsBuffer s_VertexBuffer;
    static GraphicsBuffer s_IndexBuffer;
    static GraphicsBuffer s_RangeBuffer;
    static GraphicsBuffer s_InstanceSlotBuffer;
    static GraphicsBuffer s_NormalBuffer;
    static GraphicsBuffer s_NormalMatrixBuffer;

    static readonly int _SSPTMeshVerticesId = Shader.PropertyToID("_SSPTMeshVertices");
    static readonly int _SSPTMeshIndicesId = Shader.PropertyToID("_SSPTMeshIndices");
    static readonly int _SSPTMeshRangesId = Shader.PropertyToID("_SSPTMeshRanges");
    static readonly int _SSPTInstanceMeshId = Shader.PropertyToID("_SSPTInstanceMesh");
    static readonly int _SSPTMeshNormalsId = Shader.PropertyToID("_SSPTMeshNormals");
    static readonly int _SSPTInstanceNormalMatrixId = Shader.PropertyToID("_SSPTInstanceNormalMatrix");

    static readonly int _DispatchOffsetId = Shader.PropertyToID("_DispatchOffset");
    static readonly int _VertexCountId = Shader.PropertyToID("_VertexCount");
    static readonly int _DstVertexOffsetId = Shader.PropertyToID("_DstVertexOffset");
    static readonly int _PosStrideId = Shader.PropertyToID("_PosStride");
    static readonly int _PosOffsetId = Shader.PropertyToID("_PosOffset");
    static readonly int _PosFormatId = Shader.PropertyToID("_PosFormat");
    static readonly int _PosDimId = Shader.PropertyToID("_PosDim");
    static readonly int _NormStrideId = Shader.PropertyToID("_NormStride");
    static readonly int _NormOffsetId = Shader.PropertyToID("_NormOffset");
    static readonly int _NormFormatId = Shader.PropertyToID("_NormFormat");
    static readonly int _NormDimId = Shader.PropertyToID("_NormDim");
    static readonly int _SrcPosBufferId = Shader.PropertyToID("_SrcPosBuffer");
    static readonly int _SrcNormBufferId = Shader.PropertyToID("_SrcNormBuffer");
    static readonly int _DstVerticesId = Shader.PropertyToID("_DstVertices");
    static readonly int _DstNormalsId = Shader.PropertyToID("_DstNormals");

    static readonly int _IndexStartId = Shader.PropertyToID("_IndexStart");
    static readonly int _IndexCountId = Shader.PropertyToID("_IndexCount");
    static readonly int _BaseVertexId = Shader.PropertyToID("_BaseVertex");
    static readonly int _DstIndexOffsetId = Shader.PropertyToID("_DstIndexOffset");
    static readonly int _IndexFormatId = Shader.PropertyToID("_IndexFormat");
    static readonly int _SrcIndexBufferId = Shader.PropertyToID("_SrcIndexBuffer");
    static readonly int _DstIndicesId = Shader.PropertyToID("_DstIndices");

    static readonly int _CopyCountId = Shader.PropertyToID("_CopyCount");
    static readonly int _SrcFloat4BufferId = Shader.PropertyToID("_SrcFloat4Buffer");
    static readonly int _DstFloat4BufferId = Shader.PropertyToID("_DstFloat4Buffer");
    static readonly int _SrcUintBufferId = Shader.PropertyToID("_SrcUintBuffer");
    static readonly int _DstUintBufferId = Shader.PropertyToID("_DstUintBuffer");

    public static bool IsReady => s_VertexBuffer != null && s_IndexBuffer != null
                                  && s_RangeBuffer != null && s_InstanceSlotBuffer != null
                                  && s_NormalMatrixBuffer != null;
    public static bool HasPendingCopies => s_PendingVertexCopies.Count > 0 || s_PendingIndexCopies.Count > 0
                                           || s_VertexBuffer == null || s_IndexBuffer == null;
    public static int InstanceCount => s_InstanceCount;
    public static int SlotCount => s_Slots.Count;
    public static int VertexCount => s_TotalVertices;
    public static int IndexCount => s_TotalIndices;

    public static void SetCopyShader(ComputeShader copyShader)
    {
        if (s_CopyShader == copyShader)
            return;

        s_CopyShader = copyShader;
        if (copyShader != null)
        {
            s_KernelCopyVertices = copyShader.FindKernel("CopyVertices");
            s_KernelCopyIndices = copyShader.FindKernel("CopyIndices");
            s_KernelCopyFloat4 = copyShader.FindKernel("CopyFloat4Buffer");
            s_KernelCopyUint = copyShader.FindKernel("CopyUintBuffer");
        }
        else
        {
            s_KernelCopyVertices = -1;
            s_KernelCopyIndices = -1;
            s_KernelCopyFloat4 = -1;
            s_KernelCopyUint = -1;
        }
    }

    public static void BeginCollect()
    {
        s_SlotOfInstance.Clear();
        s_NormalMatrices.Clear();
        s_InstanceCount = 0;
    }

    /// <summary>Register one (renderer, submesh) instance, geometry is queued on first sight.</summary>
    public static void AddInstance(Mesh mesh, int subMesh, Matrix4x4 localToWorld)
    {
        if (mesh == null || s_InstanceCount >= k_MaxInstances) return;

        s_SlotOfInstance.Add(EnsureSlot(mesh, subMesh));

        // Inverse transpose preserves normals under non-uniform scale.
        var nm = localToWorld.inverse.transpose;
        s_NormalMatrices.Add(new Vector4(nm.m00, nm.m01, nm.m02, nm.m03));
        s_NormalMatrices.Add(new Vector4(nm.m10, nm.m11, nm.m12, nm.m13));
        s_NormalMatrices.Add(new Vector4(nm.m20, nm.m21, nm.m22, nm.m23));
        s_NormalMatrices.Add(new Vector4(nm.m30, nm.m31, nm.m32, nm.m33));

        s_InstanceCount++;
    }

    static bool TryMapAttributeFormat(VertexAttributeFormat format, out int shaderFormat)
    {
        switch (format)
        {
            case VertexAttributeFormat.Float32: shaderFormat = 0;  return true;
            case VertexAttributeFormat.Float16: shaderFormat = 1;  return true;
            case VertexAttributeFormat.UNorm8:  shaderFormat = 2;  return true;
            case VertexAttributeFormat.SNorm8:  shaderFormat = 3;  return true;
            case VertexAttributeFormat.UNorm16: shaderFormat = 4;  return true;
            case VertexAttributeFormat.SNorm16: shaderFormat = 5;  return true;
            case VertexAttributeFormat.UInt8:   shaderFormat = 6;  return true;
            case VertexAttributeFormat.SInt8:   shaderFormat = 7;  return true;
            case VertexAttributeFormat.UInt16:  shaderFormat = 8;  return true;
            case VertexAttributeFormat.SInt16:  shaderFormat = 9;  return true;
            case VertexAttributeFormat.UInt32:  shaderFormat = 10; return true;
            case VertexAttributeFormat.SInt32:  shaderFormat = 11; return true;
            default:
                shaderFormat = 0;
                return false;
        }
    }

    static void WarnNonRawOnce(Mesh mesh, string reason)
    {
        if (s_NonRawWarned)
            return;
        s_NonRawWarned = true;
    #if UNITY_7000_0_OR_NEWER
        const string hint = "Set Default Mesh Buffer Target to Raw in Graphics Settings; falling back to geometric/ray normals.";
    #else
        const string hint = "Enable Read/Write in Mesh Import Settings; falling back to geometric/ray normals.";
    #endif
        Debug.LogWarning($"SSPT BVH: skipping smooth geometry for mesh '{mesh.name}' ({reason}). {hint}");
    }

    static MeshVertexEntry EnsureVertexEntry(Mesh mesh)
    {
        if (s_VertexEntryOfMesh.TryGetValue(mesh, out var cached))
            return cached;

        var invalid = new MeshVertexEntry { offset = 0, count = 0, valid = false };
        int vertexCount = mesh.vertexCount;
        if (vertexCount <= 0 || !mesh.HasVertexAttribute(VertexAttribute.Position))
        {
            s_VertexEntryOfMesh.Add(mesh, invalid);
            return invalid;
        }

        if (!TryMapAttributeFormat(mesh.GetVertexAttributeFormat(VertexAttribute.Position), out int posFormat))
        {
            WarnNonRawOnce(mesh, "unsupported position attribute format");
            s_VertexEntryOfMesh.Add(mesh, invalid);
            return invalid;
        }

        if (mesh.isReadable && (mesh.vertexBufferTarget & GraphicsBuffer.Target.Raw) == 0)
            mesh.vertexBufferTarget |= GraphicsBuffer.Target.Raw;

        int posStream = mesh.GetVertexAttributeStream(VertexAttribute.Position);
        GraphicsBuffer posBuf = mesh.GetVertexBuffer(posStream);
        if (posBuf == null || (posBuf.target & GraphicsBuffer.Target.Raw) == 0)
        {
            posBuf?.Dispose();
            WarnNonRawOnce(mesh, "vertex buffer does not have Raw target");
            s_VertexEntryOfMesh.Add(mesh, invalid);
            return invalid;
        }

        int posStride = mesh.GetVertexBufferStride(posStream);
        int posOffset = mesh.GetVertexAttributeOffset(VertexAttribute.Position);
        int posDim = mesh.GetVertexAttributeDimension(VertexAttribute.Position);

        // Mesh normals are optional, our compute shader falls back to geometric face normals (flat-shaded) when absent or non-Raw access.
        GraphicsBuffer normBuf = posBuf;
        bool normIsSeparate = false;
        int normStride = 0;
        int normOffset = 0;
        int normFormat = 0;
        int normDim = 0;

        if (mesh.HasVertexAttribute(VertexAttribute.Normal) &&
            TryMapAttributeFormat(mesh.GetVertexAttributeFormat(VertexAttribute.Normal), out int mappedNormFmt))
        {
            int nDim = mesh.GetVertexAttributeDimension(VertexAttribute.Normal);
            int nStream = mesh.GetVertexAttributeStream(VertexAttribute.Normal);
            if (nDim > 0)
            {
                if (nStream == posStream)
                {
                    normBuf = posBuf;
                    normStride = posStride;
                    normOffset = mesh.GetVertexAttributeOffset(VertexAttribute.Normal);
                    normFormat = mappedNormFmt;
                    normDim = nDim;
                }
                else
                {
                    var separateNormBuf = mesh.GetVertexBuffer(nStream);
                    if (separateNormBuf != null && (separateNormBuf.target & GraphicsBuffer.Target.Raw) != 0)
                    {
                        normBuf = separateNormBuf;
                        normIsSeparate = true;
                        normStride = mesh.GetVertexBufferStride(nStream);
                        normOffset = mesh.GetVertexAttributeOffset(VertexAttribute.Normal);
                        normFormat = mappedNormFmt;
                        normDim = nDim;
                    }
                    else
                    {
                        separateNormBuf?.Dispose();
                    }
                }
            }
        }

        int dstOffset = s_TotalVertices;
        s_TotalVertices += vertexCount;

        s_PendingVertexCopies.Add(new PendingVertexCopy
        {
            posBuf = posBuf,
            normBuf = normBuf,
            normIsSeparateBuffer = normIsSeparate,
            vertexCount = vertexCount,
            dstVertexOffset = dstOffset,
            posStride = posStride,
            posOffset = posOffset,
            posFormat = posFormat,
            posDim = posDim,
            normStride = normStride,
            normOffset = normOffset,
            normFormat = normFormat,
            normDim = normDim
        });

        var entry = new MeshVertexEntry { offset = dstOffset, count = vertexCount, valid = true };
        s_VertexEntryOfMesh.Add(mesh, entry);
        return entry;
    }

    static int EnsureSlot(Mesh mesh, int subMesh)
    {
        var key = (mesh.GetEntityId(), subMesh);
        if (s_SlotOf.TryGetValue(key, out int existing))
            return existing;

        var vertEntry = EnsureVertexEntry(mesh);
        Slot slot = default;

        if (vertEntry.valid && subMesh >= 0 && subMesh < mesh.subMeshCount)
        {
            var desc = mesh.GetSubMesh(subMesh);
            if (desc.topology == MeshTopology.Triangles && desc.indexCount >= 3)
            {
                if (mesh.isReadable && (mesh.indexBufferTarget & GraphicsBuffer.Target.Raw) == 0)
                    mesh.indexBufferTarget |= GraphicsBuffer.Target.Raw;

                var indexBuf = mesh.GetIndexBuffer();
                if (indexBuf != null && (indexBuf.target & GraphicsBuffer.Target.Raw) != 0)
                {
                    int dstIndexOffset = s_TotalIndices;
                    s_TotalIndices += desc.indexCount;

                    s_PendingIndexCopies.Add(new PendingIndexCopy
                    {
                        indexBuf = indexBuf,
                        indexStart = desc.indexStart,
                        indexCount = desc.indexCount,
                        baseVertex = desc.baseVertex,
                        dstIndexOffset = dstIndexOffset,
                        indexFormat = mesh.indexFormat == IndexFormat.UInt16 ? 0 : 1
                    });

                    slot = new Slot
                    {
                        vertexOffset = vertEntry.offset,
                        indexOffset = dstIndexOffset,
                        vertexCount = vertEntry.count,
                        indexCount = desc.indexCount
                    };
                }
                else
                {
                    indexBuf?.Dispose();
                    WarnNonRawOnce(mesh, "index buffer does not have Raw target");
                }
            }
        }

        int slotIndex = s_Slots.Count;
        s_Slots.Add(slot);
        s_SlotOf.Add(key, slotIndex);
        s_RangesDirty = true;
        return slotIndex;
    }

    public static void EndCollect()
    {
        if (s_InstanceCount == 0) return;

        if (s_RangesDirty)
        {
            s_RangeScratch.Clear();
            for (int i = 0; i < s_Slots.Count; i++)
            {
                var s = s_Slots[i];
                s_RangeScratch.Add(new Vector4IntDummy
                {
                    x = (uint)s.vertexOffset,
                    y = (uint)s.indexOffset,
                    z = (uint)s.vertexCount,
                    w = (uint)s.indexCount
                });
            }
            UploadBuffer(ref s_RangeBuffer, s_RangeScratch, 16);
            s_RangesDirty = false;
        }

        UploadInstanceData();
    }

    static int GrowCapacity(int current, int required, int minCapacity)
    {
        int cap = Mathf.Max(minCapacity, current);
        while (cap < required)
        {
            if (cap > int.MaxValue / 2)
                return required;
            cap *= 2;
        }
        return cap;
    }

    static void Dispatch1D(CommandBuffer cmd, ComputeShader cs, int kernel, int totalCount)
    {
        for (int offset = 0; offset < totalCount; offset += k_MaxElementsPerDispatch)
        {
            int batch = Mathf.Min(totalCount - offset, k_MaxElementsPerDispatch);
            int groups = (batch + k_ThreadGroupSize - 1) / k_ThreadGroupSize;
            cmd.SetComputeIntParam(cs, _DispatchOffsetId, offset);
            cmd.DispatchCompute(cs, kernel, groups, 1, 1);
        }
    }

    static void EnsureVertexBuffers(CommandBuffer cmd, ComputeShader cs)
    {
        int required = Mathf.Max(1, s_TotalVertices);
        if (s_VertexBuffer != null && s_NormalBuffer != null && s_VertexCapacity >= required)
            return;

        int newCapacity = GrowCapacity(s_VertexCapacity, required, k_MinVertexCapacity);
        var newVert = new GraphicsBuffer(GraphicsBuffer.Target.Structured, newCapacity, 16);
        var newNorm = new GraphicsBuffer(GraphicsBuffer.Target.Structured, newCapacity, 16);

        if (s_DispatchedVertices > 0 && cs != null && s_KernelCopyFloat4 >= 0)
        {
            if (s_VertexBuffer != null)
            {
                cmd.SetComputeIntParam(cs, _CopyCountId, s_DispatchedVertices);
                cmd.SetComputeBufferParam(cs, s_KernelCopyFloat4, _SrcFloat4BufferId, s_VertexBuffer);
                cmd.SetComputeBufferParam(cs, s_KernelCopyFloat4, _DstFloat4BufferId, newVert);
                Dispatch1D(cmd, cs, s_KernelCopyFloat4, s_DispatchedVertices);
            }
            if (s_NormalBuffer != null)
            {
                cmd.SetComputeIntParam(cs, _CopyCountId, s_DispatchedVertices);
                cmd.SetComputeBufferParam(cs, s_KernelCopyFloat4, _SrcFloat4BufferId, s_NormalBuffer);
                cmd.SetComputeBufferParam(cs, s_KernelCopyFloat4, _DstFloat4BufferId, newNorm);
                Dispatch1D(cmd, cs, s_KernelCopyFloat4, s_DispatchedVertices);
            }
        }

        PathTracingDeferredRelease.Add(s_VertexBuffer);
        PathTracingDeferredRelease.Add(s_NormalBuffer);
        s_VertexBuffer = newVert;
        s_NormalBuffer = newNorm;
        s_VertexCapacity = newCapacity;
    }

    static void EnsureIndexBuffer(CommandBuffer cmd, ComputeShader cs)
    {
        int required = Mathf.Max(1, s_TotalIndices);
        if (s_IndexBuffer != null && s_IndexCapacity >= required)
            return;

        int newCapacity = GrowCapacity(s_IndexCapacity, required, k_MinIndexCapacity);
        var newIdx = new GraphicsBuffer(GraphicsBuffer.Target.Structured, newCapacity, 4);

        if (s_DispatchedIndices > 0 && s_IndexBuffer != null && cs != null && s_KernelCopyUint >= 0)
        {
            cmd.SetComputeIntParam(cs, _CopyCountId, s_DispatchedIndices);
            cmd.SetComputeBufferParam(cs, s_KernelCopyUint, _SrcUintBufferId, s_IndexBuffer);
            cmd.SetComputeBufferParam(cs, s_KernelCopyUint, _DstUintBufferId, newIdx);
            Dispatch1D(cmd, cs, s_KernelCopyUint, s_DispatchedIndices);
        }

        PathTracingDeferredRelease.Add(s_IndexBuffer);
        s_IndexBuffer = newIdx;
        s_IndexCapacity = newCapacity;
    }

    /// <summary>Records GPU buffer resizes and raw mesh copies onto <paramref name="cmd"/> prior to BVH build/trace.</summary>
    public static void RecordGpuCopies(CommandBuffer cmd)
    {
        if (!HasPendingCopies)
            return;

        var cs = s_CopyShader;
        EnsureVertexBuffers(cmd, cs);
        EnsureIndexBuffer(cmd, cs);

        if (cs == null || s_KernelCopyVertices < 0 || s_KernelCopyIndices < 0)
        {
            ReleasePendingSourceBuffers();
            return;
        }

        for (int i = 0; i < s_PendingVertexCopies.Count; i++)
        {
            var job = s_PendingVertexCopies[i];
            cmd.SetComputeIntParam(cs, _VertexCountId, job.vertexCount);
            cmd.SetComputeIntParam(cs, _DstVertexOffsetId, job.dstVertexOffset);
            cmd.SetComputeIntParam(cs, _PosStrideId, job.posStride);
            cmd.SetComputeIntParam(cs, _PosOffsetId, job.posOffset);
            cmd.SetComputeIntParam(cs, _PosFormatId, job.posFormat);
            cmd.SetComputeIntParam(cs, _PosDimId, job.posDim);
            cmd.SetComputeIntParam(cs, _NormStrideId, job.normStride);
            cmd.SetComputeIntParam(cs, _NormOffsetId, job.normOffset);
            cmd.SetComputeIntParam(cs, _NormFormatId, job.normFormat);
            cmd.SetComputeIntParam(cs, _NormDimId, job.normDim);

            cmd.SetComputeBufferParam(cs, s_KernelCopyVertices, _SrcPosBufferId, job.posBuf);
            cmd.SetComputeBufferParam(cs, s_KernelCopyVertices, _SrcNormBufferId, job.normBuf);
            cmd.SetComputeBufferParam(cs, s_KernelCopyVertices, _DstVerticesId, s_VertexBuffer);
            cmd.SetComputeBufferParam(cs, s_KernelCopyVertices, _DstNormalsId, s_NormalBuffer);

            Dispatch1D(cmd, cs, s_KernelCopyVertices, job.vertexCount);

            // Source buffers are read asynchronously by cmd; defer disposal until the frame retires.
            PathTracingDeferredRelease.Add(job.posBuf);
            if (job.normIsSeparateBuffer)
                PathTracingDeferredRelease.Add(job.normBuf);
        }
        s_PendingVertexCopies.Clear();
        s_DispatchedVertices = s_TotalVertices;

        for (int i = 0; i < s_PendingIndexCopies.Count; i++)
        {
            var job = s_PendingIndexCopies[i];
            cmd.SetComputeIntParam(cs, _IndexStartId, job.indexStart);
            cmd.SetComputeIntParam(cs, _IndexCountId, job.indexCount);
            cmd.SetComputeIntParam(cs, _BaseVertexId, job.baseVertex);
            cmd.SetComputeIntParam(cs, _DstIndexOffsetId, job.dstIndexOffset);
            cmd.SetComputeIntParam(cs, _IndexFormatId, job.indexFormat);

            cmd.SetComputeBufferParam(cs, s_KernelCopyIndices, _SrcIndexBufferId, job.indexBuf);
            cmd.SetComputeBufferParam(cs, s_KernelCopyIndices, _DstIndicesId, s_IndexBuffer);

            Dispatch1D(cmd, cs, s_KernelCopyIndices, job.indexCount);

            PathTracingDeferredRelease.Add(job.indexBuf);
        }
        s_PendingIndexCopies.Clear();
        s_DispatchedIndices = s_TotalIndices;
    }

    static void ReleasePendingSourceBuffers()
    {
        for (int i = 0; i < s_PendingVertexCopies.Count; i++)
        {
            var job = s_PendingVertexCopies[i];
            PathTracingDeferredRelease.Add(job.posBuf);
            if (job.normIsSeparateBuffer)
                PathTracingDeferredRelease.Add(job.normBuf);
        }
        s_PendingVertexCopies.Clear();

        for (int i = 0; i < s_PendingIndexCopies.Count; i++)
            PathTracingDeferredRelease.Add(s_PendingIndexCopies[i].indexBuf);
        s_PendingIndexCopies.Clear();
    }

    static void UploadInstanceData()
    {
        UploadBuffer(ref s_InstanceSlotBuffer, s_SlotOfInstance, 4);
        UploadBuffer(ref s_NormalMatrixBuffer, s_NormalMatrices, 16);
        s_TransformsDirty = false;
    }

    static void UploadBuffer<T>(ref GraphicsBuffer buffer, List<T> data, int stride) where T : struct
    {
        int count = Mathf.Max(1, data.Count);
        if (buffer == null || buffer.count != count)
        {
            PathTracingDeferredRelease.Add(buffer);
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, stride);
        }
        if (data.Count > 0)
            buffer.SetData(data);
    }

    public static void Bind(CommandBuffer cmd, ComputeShader cs, int kernel)
    {
        if (!IsReady) return;
        cmd.SetComputeBufferParam(cs, kernel, _SSPTMeshVerticesId, s_VertexBuffer);
        cmd.SetComputeBufferParam(cs, kernel, _SSPTMeshIndicesId, s_IndexBuffer);
        cmd.SetComputeBufferParam(cs, kernel, _SSPTMeshRangesId, s_RangeBuffer);
        cmd.SetComputeBufferParam(cs, kernel, _SSPTInstanceMeshId, s_InstanceSlotBuffer);
        if (s_NormalBuffer != null)
            cmd.SetComputeBufferParam(cs, kernel, _SSPTMeshNormalsId, s_NormalBuffer);
        cmd.SetComputeBufferParam(cs, kernel, _SSPTInstanceNormalMatrixId, s_NormalMatrixBuffer);
    }

    /// <summary>Updates one instance transform on CPU; call <see cref="FlushTransforms"/> once after batch edits.</summary>
    public static void SetTransformLocal(int instanceID, Matrix4x4 localToWorld)
    {
        int o = instanceID * 4;
        if (o < 0 || o + 3 >= s_NormalMatrices.Count) return;

        var nm = localToWorld.inverse.transpose;
        s_NormalMatrices[o + 0] = new Vector4(nm.m00, nm.m01, nm.m02, nm.m03);
        s_NormalMatrices[o + 1] = new Vector4(nm.m10, nm.m11, nm.m12, nm.m13);
        s_NormalMatrices[o + 2] = new Vector4(nm.m20, nm.m21, nm.m22, nm.m23);
        s_NormalMatrices[o + 3] = new Vector4(nm.m30, nm.m31, nm.m32, nm.m33);

        s_TransformsDirty = true;
    }

    /// <summary>Upload pending transform edits. No-op when nothing changed or the scene is empty.</summary>
    public static void FlushTransforms()
    {
        // Skip when empty to avoid allocating a 1-element placeholder buffer.
        if (!s_TransformsDirty || s_InstanceCount == 0) return;

        UploadBuffer(ref s_NormalMatrixBuffer, s_NormalMatrices, 16);
        s_TransformsDirty = false;
    }

    /// <summary>Convenience for a single out-of-loop edit.</summary>
    public static void UpdateTransform(int instanceID, Matrix4x4 localToWorld)
    {
        SetTransformLocal(instanceID, localToWorld);
        FlushTransforms();
    }

    public static void Release()
    {
        ReleasePendingSourceBuffers();

        PathTracingDeferredRelease.Add(s_VertexBuffer); s_VertexBuffer = null;
        PathTracingDeferredRelease.Add(s_IndexBuffer); s_IndexBuffer = null;
        PathTracingDeferredRelease.Add(s_RangeBuffer); s_RangeBuffer = null;
        PathTracingDeferredRelease.Add(s_InstanceSlotBuffer); s_InstanceSlotBuffer = null;
        PathTracingDeferredRelease.Add(s_NormalBuffer); s_NormalBuffer = null;
        PathTracingDeferredRelease.Add(s_NormalMatrixBuffer); s_NormalMatrixBuffer = null;

        s_Slots.Clear();
        s_SlotOf.Clear();
        s_VertexEntryOfMesh.Clear();
        s_RangeScratch.Clear();
        s_SlotOfInstance.Clear();
        s_NormalMatrices.Clear();
        s_TotalVertices = 0;
        s_TotalIndices = 0;
        s_DispatchedVertices = 0;
        s_DispatchedIndices = 0;
        s_VertexCapacity = 0;
        s_IndexCapacity = 0;
        s_InstanceCount = 0;
        s_TransformsDirty = false;
        s_RangesDirty = true;
    }
}
