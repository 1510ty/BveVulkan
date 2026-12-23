
using System;
using System.IO;

using Silk.NET.Vulkan;

using BveVulkan.Graphics.Core;
using BveVulkan.Graphics.Resources;

namespace BveVulkan.Graphics.Pipeline
{
    public sealed unsafe class GraphicsPipeline : IDisposable
    {
        private const string VertexShaderResource =
            "BveVulkan.Graphics.Shaders.model.vert.spv";

        private const string FragmentShaderResource =
            "BveVulkan.Graphics.Shaders.model.frag.spv";
        
        private DescriptorSetLayout _textureDescriptorSetLayout;
        
        private const uint VertexStride = 32;
        private const uint PushConstantSize = 80;

        private readonly VulkanContext _context;
        private readonly SwapchainRenderTargets _renderTargets;

        private PipelineLayout _pipelineLayout;

        private Silk.NET.Vulkan.Pipeline _pipeline;
        private Silk.NET.Vulkan.Pipeline _depthWriteDisabledPipeline;
        

        private bool _initialized;
        private bool _disposed;

        public bool IsInitialized => _initialized;

        public PipelineLayout Layout
        {
            get
            {
                EnsureInitialized();
                return _pipelineLayout;
            }
        }

        public Silk.NET.Vulkan.Pipeline Handle
        {
            get
            {
                EnsureInitialized();
                return _pipeline;
            }
        }
        
        public DescriptorSetLayout TextureDescriptorSetLayout
        {
            get
            {
                EnsureInitialized();
                return _textureDescriptorSetLayout;
            }
        }

        public Silk.NET.Vulkan.Pipeline DepthWriteDisabledHandle
        {
            get
            {
                EnsureInitialized();
                return _depthWriteDisabledPipeline;
            }
        }

        public GraphicsPipeline(
            VulkanContext context,
            SwapchainRenderTargets renderTargets)
        {
            _context = context
                ?? throw new ArgumentNullException(nameof(context));

            _renderTargets = renderTargets
                ?? throw new ArgumentNullException(nameof(renderTargets));
        }

        public string Initialize()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(GraphicsPipeline));

            if (_initialized)
                throw new InvalidOperationException(
                    "GraphicsPipeline is already initialized.");

            if (!_context.IsInitialized)
                throw new InvalidOperationException(
                    "VulkanContext is not initialized.");

            if (!_renderTargets.IsInitialized)
                throw new InvalidOperationException(
                    "SwapchainRenderTargets is not initialized.");

            ShaderModule vertexModule = default;
            ShaderModule fragmentModule = default;

            try
            {
                byte[] vertexCode =
                    ReadEmbeddedShader(VertexShaderResource);

                byte[] fragmentCode =
                    ReadEmbeddedShader(FragmentShaderResource);

                vertexModule = CreateShaderModule(vertexCode);
                fragmentModule = CreateShaderModule(fragmentCode);

                CreateDescriptorSetLayout();

                CreatePipelineLayout();

                _pipeline = CreateGraphicsPipeline(
                    vertexModule,
                    fragmentModule,
                    true);

                _depthWriteDisabledPipeline = CreateGraphicsPipeline(
                    vertexModule,
                    fragmentModule,
                    false);

                _initialized = true;

                return string.Join(
                    Environment.NewLine,
                    new[]
                    {
                        "===== Graphics Pipeline =====",
                        "Vertex Shader: Loaded",
                        "Fragment Shader: Loaded",
                        "Vertex Input: Position3 / Normal3 / UV2",
                        "Vertex Stride: 32 bytes",
                        "Push Constants: 64 bytes",
                        "Depth Test: Enabled",
                        "Depth Write: Enabled / Disabled variants",
                        "Graphics Pipelines: 2",
                        "Primitive Topology: TriangleList",
                        "Viewport: Dynamic"
                    });
            }
            catch
            {
                DestroyResources();
                throw;
            }
            finally
            {
                if (fragmentModule.Handle != 0 &&
                    _context.IsInitialized)
                {
                    _context.Api.DestroyShaderModule(
                        _context.Device,
                        fragmentModule,
                        null);
                }

                if (vertexModule.Handle != 0 &&
                    _context.IsInitialized)
                {
                    _context.Api.DestroyShaderModule(
                        _context.Device,
                        vertexModule,
                        null);
                }
            }
        }

        private static byte[] ReadEmbeddedShader(string resourceName)
        {
            using (Stream stream =
                typeof(GraphicsPipeline).Assembly
                    .GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                {
                    throw new FileNotFoundException(
                        "Embedded shader resource was not found.",
                        resourceName);
                }

                using (MemoryStream memory = new MemoryStream())
                {
                    stream.CopyTo(memory);

                    byte[] code = memory.ToArray();

                    ValidateSpirV(code, resourceName);

                    return code;
                }
            }
        }

        private static void ValidateSpirV(
            byte[] code,
            string resourceName)
        {
            if (code.Length < 20 ||
                code.Length % sizeof(uint) != 0)
            {
                throw new InvalidDataException(
                    $"Invalid SPIR-V size: {resourceName}");
            }

            uint magic = BitConverter.ToUInt32(code, 0);

            if (magic != 0x07230203u)
            {
                throw new InvalidDataException(
                    $"Invalid SPIR-V magic number: {resourceName}");
            }
        }

        private ShaderModule CreateShaderModule(byte[] code)
        {
            ShaderModuleCreateInfo createInfo = new()
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)code.Length
            };

            fixed (byte* codePointer = code)
            {
                createInfo.PCode = (uint*)codePointer;

                Result result = _context.Api.CreateShaderModule(
                    _context.Device,
                    in createInfo,
                    null,
                    out ShaderModule shaderModule);

                EnsureSuccess(result, "CreateShaderModule");

                return shaderModule;
            }
        }

        private void CreateDescriptorSetLayout()
        {
            DescriptorSetLayoutBinding binding = new()
            {
                Binding = 0,
                DescriptorType = DescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.FragmentBit,
                PImmutableSamplers = null
            };

            DescriptorSetLayoutCreateInfo createInfo = new()
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,

                BindingCount = 1,
                PBindings = &binding
            };

            Result result =
                _context.Api.CreateDescriptorSetLayout(
                    _context.Device,
                    in createInfo,
                    null,
                    out _textureDescriptorSetLayout);

            EnsureSuccess(result, "CreateTextureDescriptorSetLayout");
        }
        
        
        
        private void CreatePipelineLayout()
        {
            PushConstantRange pushRange = new()
            {
                StageFlags =
                    ShaderStageFlags.VertexBit |
                    ShaderStageFlags.FragmentBit,

                Offset = 0,
                Size = PushConstantSize
            };

            DescriptorSetLayout textureLayout =
                _textureDescriptorSetLayout;

            PipelineLayoutCreateInfo createInfo = new()
            {
                SType = StructureType.PipelineLayoutCreateInfo,

                SetLayoutCount = 1,
                PSetLayouts = &textureLayout,

                PushConstantRangeCount = 1,
                PPushConstantRanges = &pushRange
            };

            Result result = _context.Api.CreatePipelineLayout(
                _context.Device,
                in createInfo,
                null,
                out _pipelineLayout);

            EnsureSuccess(result, "CreatePipelineLayout");
        }

        private Silk.NET.Vulkan.Pipeline CreateGraphicsPipeline(
            ShaderModule vertexModule,
            ShaderModule fragmentModule,
            bool depthWriteEnable)
        {
            byte* entryPoint = stackalloc byte[5];

            entryPoint[0] = (byte)'m';
            entryPoint[1] = (byte)'a';
            entryPoint[2] = (byte)'i';
            entryPoint[3] = (byte)'n';
            entryPoint[4] = 0;

            PipelineShaderStageCreateInfo* shaderStages =
                stackalloc PipelineShaderStageCreateInfo[2];

            shaderStages[0] = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.VertexBit,
                Module = vertexModule,
                PName = entryPoint
            };

            shaderStages[1] = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.FragmentBit,
                Module = fragmentModule,
                PName = entryPoint
            };

            // Vertex input: Position3 / Normal3 / UV2.

            VertexInputBindingDescription binding = new()
            {
                Binding = 0,
                Stride = VertexStride,
                InputRate = VertexInputRate.Vertex
            };

            VertexInputAttributeDescription* attributes =
                stackalloc VertexInputAttributeDescription[3];

            attributes[0] = new VertexInputAttributeDescription
            {
                Location = 0,
                Binding = 0,
                Format = Format.R32G32B32Sfloat,
                Offset = 0
            };

            attributes[1] = new VertexInputAttributeDescription
            {
                Location = 1,
                Binding = 0,
                Format = Format.R32G32B32Sfloat,
                Offset = 12
            };

            attributes[2] = new VertexInputAttributeDescription
            {
                Location = 2,
                Binding = 0,
                Format = Format.R32G32Sfloat,
                Offset = 24
            };

            PipelineVertexInputStateCreateInfo vertexInput = new()
            {
                SType =
                    StructureType.PipelineVertexInputStateCreateInfo,

                VertexBindingDescriptionCount = 1,
                PVertexBindingDescriptions = &binding,

                VertexAttributeDescriptionCount = 3,
                PVertexAttributeDescriptions = attributes
            };

            PipelineInputAssemblyStateCreateInfo inputAssembly = new()
            {
                SType =
                    StructureType.PipelineInputAssemblyStateCreateInfo,

                Topology = PrimitiveTopology.TriangleList,
                PrimitiveRestartEnable = false
            };

            PipelineViewportStateCreateInfo viewportState = new()
            {
                SType =
                    StructureType.PipelineViewportStateCreateInfo,

                ViewportCount = 1,
                PViewports = null,

                ScissorCount = 1,
                PScissors = null
            };

            PipelineRasterizationStateCreateInfo rasterization = new()
            {
                SType =
                    StructureType.PipelineRasterizationStateCreateInfo,

                DepthClampEnable = false,
                RasterizerDiscardEnable = false,

                PolygonMode = PolygonMode.Fill,
                CullMode = CullModeFlags.None,
                FrontFace = FrontFace.CounterClockwise,

                DepthBiasEnable = false,
                LineWidth = 1.0f
            };

            PipelineMultisampleStateCreateInfo multisampling = new()
            {
                SType =
                    StructureType.PipelineMultisampleStateCreateInfo,

                SampleShadingEnable = false,
                RasterizationSamples = SampleCountFlags.Count1Bit
            };

            PipelineDepthStencilStateCreateInfo depthStencil = new()
            {
                SType =
                    StructureType.PipelineDepthStencilStateCreateInfo,

                DepthTestEnable = true,
                DepthWriteEnable = depthWriteEnable,
                DepthCompareOp = CompareOp.LessOrEqual,

                DepthBoundsTestEnable = false,
                StencilTestEnable = false,

                MinDepthBounds = 0.0f,
                MaxDepthBounds = 1.0f
            };

            PipelineColorBlendAttachmentState colorAttachment = new()
            {
                BlendEnable = true,

                SrcColorBlendFactor = BlendFactor.SrcAlpha,
                DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha,
                ColorBlendOp = BlendOp.Add,

                SrcAlphaBlendFactor = BlendFactor.One,
                DstAlphaBlendFactor = BlendFactor.OneMinusSrcAlpha,
                AlphaBlendOp = BlendOp.Add,

                ColorWriteMask =
                    ColorComponentFlags.RBit |
                    ColorComponentFlags.GBit |
                    ColorComponentFlags.BBit |
                    ColorComponentFlags.ABit
            };

            PipelineColorBlendStateCreateInfo colorBlending = new()
            {
                SType =
                    StructureType.PipelineColorBlendStateCreateInfo,

                LogicOpEnable = false,
                LogicOp = LogicOp.Copy,

                AttachmentCount = 1,
                PAttachments = &colorAttachment
            };

            DynamicState* dynamicStates = stackalloc DynamicState[2];

            dynamicStates[0] = DynamicState.Viewport;
            dynamicStates[1] = DynamicState.Scissor;

            PipelineDynamicStateCreateInfo dynamicState = new()
            {
                SType =
                    StructureType.PipelineDynamicStateCreateInfo,

                DynamicStateCount = 2,
                PDynamicStates = dynamicStates
            };

            GraphicsPipelineCreateInfo pipelineInfo = new()
            {
                SType = StructureType.GraphicsPipelineCreateInfo,

                StageCount = 2,
                PStages = shaderStages,

                PVertexInputState = &vertexInput,
                PInputAssemblyState = &inputAssembly,
                PViewportState = &viewportState,
                PRasterizationState = &rasterization,
                PMultisampleState = &multisampling,
                PDepthStencilState = &depthStencil,

                PColorBlendState = &colorBlending,
                PDynamicState = &dynamicState,

                Layout = _pipelineLayout,
                RenderPass = _renderTargets.RenderPass,
                Subpass = 0,

                BasePipelineHandle = default,
                BasePipelineIndex = -1
            };
            

            Result result = _context.Api.CreateGraphicsPipelines(
                _context.Device,
                default,
                1,
                in pipelineInfo,
                null,
                out Silk.NET.Vulkan.Pipeline pipeline);

            EnsureSuccess(result, "CreateGraphicsPipelines");

            return pipeline;
        }

        private void EnsureInitialized()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(GraphicsPipeline));

            if (!_initialized)
                throw new InvalidOperationException(
                    "GraphicsPipeline is not initialized.");
        }

        private static void EnsureSuccess(
            Result result,
            string operation)
        {
            if (result != Result.Success)
            {
                throw new InvalidOperationException(
                    $"{operation} failed: {result}");
            }
        }

        
        private void DestroyResources()
        {
            if (_context.IsInitialized)
            {
                if (_depthWriteDisabledPipeline.Handle != 0)
                {
                    _context.Api.DestroyPipeline(
                        _context.Device,
                        _depthWriteDisabledPipeline,
                        null);
                }

                if (_pipeline.Handle != 0)
                {
                    _context.Api.DestroyPipeline(
                        _context.Device,
                        _pipeline,
                        null);
                }

                if (_pipelineLayout.Handle != 0)
                {
                    _context.Api.DestroyPipelineLayout(
                        _context.Device,
                        _pipelineLayout,
                        null);
                }

                if (_textureDescriptorSetLayout.Handle != 0)
                {
                    _context.Api.DestroyDescriptorSetLayout(
                        _context.Device,
                        _textureDescriptorSetLayout,
                        null);
                }
            }

            _depthWriteDisabledPipeline = default;
            _pipeline = default;
            _pipelineLayout = default;
            _textureDescriptorSetLayout = default;

            _initialized = false;
        }
        
        public void Dispose()
        {
            if (_disposed)
                return;

            DestroyResources();
            _disposed = true;
        }
    }
}
