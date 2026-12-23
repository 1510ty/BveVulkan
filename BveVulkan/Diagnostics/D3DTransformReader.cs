
using BveTypes.ClassWrappers;
using System;
using System.Globalization;
using System.Reflection;

namespace BveVulkan.Diagnostics
{
    internal sealed class D3DTransformReader
    {
        private const BindingFlags InstanceFlags =
            BindingFlags.Instance |
            BindingFlags.Public |
            BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly;

        private const BindingFlags StaticFlags =
            BindingFlags.Static |
            BindingFlags.Public |
            BindingFlags.NonPublic |
            BindingFlags.FlattenHierarchy;

        private static readonly string[] MatrixNames =
        {
            "M11", "M12", "M13", "M14",
            "M21", "M22", "M23", "M24",
            "M31", "M32", "M33", "M34",
            "M41", "M42", "M43", "M44"
        };

        private readonly object _device;
        private readonly MethodInfo _getTransform;
        private readonly object[] _arguments = new object[1];

        private readonly object _worldState;
        private readonly object _viewState;
        private readonly object _projectionState;

        private readonly MemberInfo[] _matrixMembers =
            new MemberInfo[16];

        public D3DTransformReader()
        {
            // Direct3DProvider.Instance を Reflection で取得。
            object provider = ReadStaticMember(
                typeof(Direct3DProvider),
                "Instance"
            );

            if (provider == null)
                throw new InvalidOperationException(
                    "Direct3DProvider.Instance is null."
                );

            // SlimDX.Device をコンパイル時に参照せず取得。
            _device = ReadMember(provider, "Device");

            if (_device == null)
                throw new InvalidOperationException(
                    "Direct3DProvider.Device is null."
                );

            // Device.GetTransform(TransformState) を探す。
            _getTransform = FindGetTransform(_device.GetType());

            Type stateType =
                _getTransform.GetParameters()[0].ParameterType;

            _worldState = Enum.Parse(
                stateType,
                "World",
                true
            );

            _viewState = Enum.Parse(
                stateType,
                "View",
                true
            );

            _projectionState = Enum.Parse(
                stateType,
                "Projection",
                true
            );

            // 戻り値 Matrix の M11～M44 を事前に解決。
            Type matrixType = _getTransform.ReturnType;

            for (int i = 0; i < MatrixNames.Length; i++)
            {
                _matrixMembers[i] = FindMember(
                    matrixType,
                    MatrixNames[i]
                );

                if (_matrixMembers[i] == null)
                {
                    throw new MissingMemberException(
                        matrixType.FullName,
                        MatrixNames[i]
                    );
                }
            }
        }

        public TransformSnapshot Capture()
        {
            return new TransformSnapshot(
                ReadMatrix(_worldState),
                ReadMatrix(_viewState),
                ReadMatrix(_projectionState)
            );
        }

        private float[] ReadMatrix(object state)
        {
            _arguments[0] = state;

            object matrix;

            try
            {
                matrix = _getTransform.Invoke(
                    _device,
                    _arguments
                );
            }
            catch (TargetInvocationException ex)
                when (ex.InnerException != null)
            {
                throw new InvalidOperationException(
                    "Device.GetTransform failed.",
                    ex.InnerException
                );
            }

            if (matrix == null)
                throw new InvalidOperationException(
                    "Device.GetTransform returned null."
                );

            float[] result = new float[16];

            for (int i = 0; i < 16; i++)
            {
                object value = ReadComponent(
                    matrix,
                    _matrixMembers[i]
                );

                result[i] = Convert.ToSingle(
                    value,
                    CultureInfo.InvariantCulture
                );
            }

            return result;
        }

        private static MethodInfo FindGetTransform(Type deviceType)
        {
            foreach (MethodInfo method in deviceType.GetMethods(
                         BindingFlags.Instance |
                         BindingFlags.Public |
                         BindingFlags.NonPublic))
            {
                if (method.Name != "GetTransform")
                    continue;

                ParameterInfo[] parameters =
                    method.GetParameters();

                if (parameters.Length != 1)
                    continue;

                if (!parameters[0].ParameterType.IsEnum)
                    continue;

                return method;
            }

            throw new MissingMethodException(
                deviceType.FullName,
                "GetTransform(TransformState)"
            );
        }

        private static object ReadStaticMember(
            Type type,
            string name)
        {
            PropertyInfo property =
                type.GetProperty(name, StaticFlags);

            if (property != null &&
                property.GetIndexParameters().Length == 0)
            {
                return property.GetValue(null, null);
            }

            FieldInfo field = type.GetField(name, StaticFlags);

            if (field != null)
                return field.GetValue(null);

            throw new MissingMemberException(
                type.FullName,
                name
            );
        }

        private static object ReadMember(
            object target,
            string name)
        {
            if (target == null)
                return null;

            for (
                Type type = target.GetType();
                type != null;
                type = type.BaseType
            )
            {
                PropertyInfo property =
                    type.GetProperty(name, InstanceFlags);

                if (property != null &&
                    property.CanRead &&
                    property.GetIndexParameters().Length == 0)
                {
                    return property.GetValue(target, null);
                }

                FieldInfo field =
                    type.GetField(name, InstanceFlags);

                if (field != null)
                    return field.GetValue(target);
            }

            throw new MissingMemberException(
                target.GetType().FullName,
                name
            );
        }

        private static MemberInfo FindMember(
            Type type,
            string name)
        {
            const BindingFlags flags =
                BindingFlags.Instance |
                BindingFlags.Public |
                BindingFlags.NonPublic;

            FieldInfo field = type.GetField(name, flags);

            if (field != null)
                return field;

            PropertyInfo property = type.GetProperty(name, flags);

            if (property != null &&
                property.CanRead &&
                property.GetIndexParameters().Length == 0)
            {
                return property;
            }

            return null;
        }

        private static object ReadComponent(
            object target,
            MemberInfo member)
        {
            if (member is FieldInfo field)
                return field.GetValue(target);

            if (member is PropertyInfo property)
                return property.GetValue(target, null);

            throw new InvalidOperationException(
                "Unsupported matrix member."
            );
        }
    }

    internal sealed class TransformSnapshot
    {
        public float[] World { get; }
        public float[] View { get; }
        public float[] Projection { get; }

        public TransformSnapshot(
            float[] world,
            float[] view,
            float[] projection)
        {
            World = world;
            View = view;
            Projection = projection;
        }
    }
}
