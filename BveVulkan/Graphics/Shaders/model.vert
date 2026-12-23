#version 450

layout(location = 0) in vec3 inPosition;
layout(location = 1) in vec3 inNormal;
layout(location = 2) in vec2 inUV;

layout(location = 0) out vec2 fragUV;

layout(push_constant) uniform DrawConstants
{
    mat4 mvp;
    vec4 diffuse;
} pc;

void main()
{
    gl_Position = pc.mvp * vec4(inPosition, 1.0);
    fragUV = inUV;
}