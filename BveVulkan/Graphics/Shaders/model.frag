#version 450

layout(location = 0) in vec2 fragUV;

layout(set = 0, binding = 0) uniform sampler2D modelTexture;

layout(push_constant) uniform DrawConstants
{
    mat4 mvp;
    vec4 diffuse;
} pc;

layout(location = 0) out vec4 outColor;

void main()
{
    vec4 texel = texture(modelTexture, fragUV);
    outColor = texel * pc.diffuse;
}