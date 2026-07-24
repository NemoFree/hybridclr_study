//
// Program.cs — HybridCLR 核心原理最小实现（C# 版）
//
// 演示 HybridCLR 对 il2cpp 做的四大核心改动：
//   1. Image ID 分段方案 + Hook 模式（元数据动态注册）
//   2. IL → 寄存器 IR Transform（指令集转换）
//   3. 寄存器解释器（解释执行）
//   4. MethodInfo 函数指针重定向（AOT ↔ Interpreter 互通）
//
// 运行: dotnet run
//

using System;
using System.Collections.Generic;

namespace HybridCLRDemo;

// ============================================================================
// 第一部分：Image ID 分段方案 + Hook 模式
// ============================================================================
// 对应 HybridCLR metadata 模块
// 核心思想：用一个 uint32 的高位编码 imageId，低位编码局部索引
//           通过检查高位就能区分 AOT(0) 还是 Interpreter(>0) 的元数据

static class MetadataIndex
{
    public const ushort AOT_IMAGE_ID = 0;

    /// 编码：imageId(高16位) + localIndex(低16位)
    public static uint Encode(ushort imageId, ushort localIndex)
        => ((uint)imageId << 16) | localIndex;

    public static ushort GetImageId(uint index) => (ushort)(index >> 16);
    public static ushort GetLocalIndex(uint index) => (ushort)(index & 0xFFFF);

    /// 判断是否为解释器（动态加载）的元数据
    /// 这就是 HybridCLR 在每个元数据访问函数中插入的 hook 判断
    public static bool IsInterpreter(uint index) => GetImageId(index) != AOT_IMAGE_ID;
}

/// <summary>
/// 单个 Image 的元数据（模拟一个 DLL）
/// </summary>
class ImageMetadata
{
    public ushort ImageId;
    public string Name = "";
    public List<string> Strings = new();
    public List<string> MethodNames = new();
}

/// <summary>
/// 全局元数据管理器（模拟 il2cpp GlobalMetadata + HybridCLR 扩展）
///
/// Hook 模式的核心：每个元数据访问函数都插入 IsInterpreter 判断
/// 对比 il2cpp 原始代码：
///   string GetString(uint index) { return _aotStrings[index]; }
/// HybridCLR 修改后：
///   string GetString(uint index) {
///       if (IsInterpreter(index)) return _interpreterStrings[index];
///       return _aotStrings[index];  // 原始逻辑不变
///   }
/// </summary>
class GlobalMetadata
{
    public static GlobalMetadata Instance { get; } = new();

    private readonly ImageMetadata _aotImage = new() { ImageId = 0, Name = "GameAssembly.dll" };
    private readonly List<ImageMetadata> _interpreterImages = new();
    private ushort _nextImageId = 1;

    public ushort RegisterAOTImage(string name)
    {
        _aotImage.Name = name;
        return 0;
    }

    public ushort RegisterInterpreterImage(string name)
    {
        var img = new ImageMetadata { ImageId = _nextImageId++, Name = name };
        _interpreterImages.Add(img);
        return img.ImageId;
    }

    public uint AddString(ushort imageId, string str)
    {
        var img = GetImage(imageId);
        ushort localIdx = (ushort)img.Strings.Count;
        img.Strings.Add(str);
        return MetadataIndex.Encode(imageId, localIdx);
    }

    public uint AddMethodName(ushort imageId, string name)
    {
        var img = GetImage(imageId);
        ushort localIdx = (ushort)img.MethodNames.Count;
        img.MethodNames.Add(name);
        return MetadataIndex.Encode(imageId, localIdx);
    }

    // ================================================================
    // Hook 模式：元数据访问函数
    // ================================================================
    // 每个函数都有相同的模式：先检查 IsInterpreter，是则走解释器路径

    public string GetStringFromIndex(uint index)
    {
        // ==={{ hybridclr hook
        if (MetadataIndex.IsInterpreter(index))
        {
            var img = GetImage(MetadataIndex.GetImageId(index));
            return img.Strings[MetadataIndex.GetLocalIndex(index)];
        }
        // ===}} hybridclr hook

        // 原始 AOT 逻辑
        return _aotImage.Strings[MetadataIndex.GetLocalIndex(index)];
    }

    public string GetMethodNameFromIndex(uint index)
    {
        // ==={{ hybridclr hook
        if (MetadataIndex.IsInterpreter(index))
        {
            var img = GetImage(MetadataIndex.GetImageId(index));
            return img.MethodNames[MetadataIndex.GetLocalIndex(index)];
        }
        // ===}} hybridclr hook

        // 原始 AOT 逻辑
        return _aotImage.MethodNames[MetadataIndex.GetLocalIndex(index)];
    }

    private ImageMetadata GetImage(ushort imageId)
    {
        if (imageId == 0) return _aotImage;
        foreach (var img in _interpreterImages)
            if (img.ImageId == imageId) return img;
        throw new Exception($"Image not found: {imageId}");
    }
}

// ============================================================================
// 第二部分：IL 指令集（基于栈）与 IR 指令集（基于寄存器）
// ============================================================================

enum ILOpcode : byte
{
    LDC_I4 = 0x01,  // push int32 常量
    LDARG  = 0x02,  // push 参数
    LDLOC  = 0x03,  // push 局部变量
    STLOC  = 0x04,  // pop 存入局部变量
    ADD    = 0x05,  // pop 2, push 和
    SUB    = 0x06,  // pop 2, push 差
    MUL    = 0x07,  // pop 2, push 积
    CALL   = 0x08,  // 调用方法
    RET    = 0x09,  // 返回
}

struct ILInstruction
{
    public ILOpcode Opcode;
    public int Operand;

    public ILInstruction(ILOpcode op, int operand = 0)
    {
        Opcode = op;
        Operand = operand;
    }
}

struct ILMethodBody
{
    public List<ILInstruction> Instructions;
    public int MaxStack;
    public int ArgCount;
    public int LocalCount;
}

enum IROpcode : byte
{
    NOP    = 0x00,
    LDC_I4 = 0x01,  // ret = imm
    LDARG  = 0x02,  // ret = arg[imm]
    LDLOC  = 0x03,  // ret = local[imm]
    STLOC  = 0x04,  // local[ret] = op1
    ADD_I4 = 0x05,  // ret = op1 + op2
    SUB_I4 = 0x06,  // ret = op1 - op2
    MUL_I4 = 0x07,  // ret = op1 * op2
    CALL   = 0x08,  // 调用方法
    RET    = 0x09,  // return ret
}

/// <summary>
/// IR 指令：ret/op1/op2 是 localVarBase 数组中的偏移量
/// </summary>
struct IRInstruction
{
    public IROpcode Opcode;
    public ushort Ret;
    public ushort Op1;
    public ushort Op2;
    public int Imm;

    public IRInstruction(IROpcode op) { Opcode = op; Ret = 0; Op1 = 0; Op2 = 0; Imm = 0; }
}

class IRMethodBody
{
    public List<IRInstruction> Instructions = new();
    public int LocalVarSize;
    public int ArgCount;
    public int LocalCount;
}

// ============================================================================
// 第三部分：MethodInfo 与函数指针重定向
// ============================================================================

/// <summary>
/// 方法委托类型（模拟 il2cpp 的 methodPointer）
/// </summary>
delegate int MethodEntry(int[] args, MethodInfo method);

/// <summary>
/// 方法元数据（模拟 il2cpp MethodInfo）
/// 关键字段：MethodPointer —— AOT 方法指向原生代码，解释器方法指向 Interpreter.Entry
/// </summary>
class MethodInfo
{
    public uint NameIndex;
    public ushort ImageId;
    public bool IsInterpreted;
    public MethodEntry? MethodPointer;
    public ILMethodBody ILBody;       // IL 方法体（仅解释器方法）
    public IRMethodBody? IRBody;      // transform 后的 IR（缓存）
    public int ArgCount;
    public string Name => GlobalMetadata.Instance.GetMethodNameFromIndex(NameIndex);
}

/// <summary>
/// 方法注册表
/// </summary>
static class MethodRegistry
{
    public static List<MethodInfo> Methods { get; } = new();

    public static MethodInfo RegisterAOTMethod(string name, MethodEntry nativePtr, int argCount)
    {
        var m = new MethodInfo
        {
            NameIndex = GlobalMetadata.Instance.AddMethodName(0, name),
            ImageId = 0,
            IsInterpreted = false,
            MethodPointer = nativePtr,
            ArgCount = argCount
        };
        Methods.Add(m);
        return m;
    }

    public static MethodInfo RegisterInterpreterMethod(ushort imageId, string name,
        ILMethodBody ilBody, int argCount)
    {
        var m = new MethodInfo
        {
            NameIndex = GlobalMetadata.Instance.AddMethodName(imageId, name),
            ImageId = imageId,
            IsInterpreted = true,
            MethodPointer = null,  // 稍后设置为 Interpreter.Entry
            ILBody = ilBody,
            ArgCount = argCount
        };
        Methods.Add(m);
        return m;
    }
}

// ============================================================================
// 第四部分：IL → 寄存器 IR Transform
// ============================================================================
// 对应 HybridCLR transform 模块 (HiTransform::Transform)
// 核心思路：模拟 IL 求值栈，将栈操作转换为寄存器操作

static class ILToIRTransform
{
    public static IRMethodBody Transform(ILMethodBody il)
    {
        var ir = new IRMethodBody
        {
            ArgCount = il.ArgCount,
            LocalCount = il.LocalCount
        };

        // localVarBase 布局: [args] [locals] [stack slots]
        int baseOffset = il.ArgCount + il.LocalCount;

        // 模拟求值栈：记录每个栈条目在 localVarBase 中的偏移
        var evalStack = new Stack<ushort>();
        int nextStackSlot = baseOffset;

        foreach (var ilInst in il.Instructions)
        {
            switch (ilInst.Opcode)
            {
                case ILOpcode.LDC_I4:
                {
                    ushort slot = (ushort)nextStackSlot++;
                    evalStack.Push(slot);
                    ir.Instructions.Add(new IRInstruction(IROpcode.LDC_I4)
                    {
                        Ret = slot,
                        Imm = ilInst.Operand
                    });
                    break;
                }

                case ILOpcode.LDARG:
                {
                    ushort slot = (ushort)nextStackSlot++;
                    evalStack.Push(slot);
                    ir.Instructions.Add(new IRInstruction(IROpcode.LDARG)
                    {
                        Ret = slot,
                        Imm = ilInst.Operand  // 参数索引
                    });
                    break;
                }

                case ILOpcode.LDLOC:
                {
                    ushort slot = (ushort)nextStackSlot++;
                    evalStack.Push(slot);
                    ir.Instructions.Add(new IRInstruction(IROpcode.LDLOC)
                    {
                        Ret = slot,
                        Imm = ilInst.Operand
                    });
                    break;
                }

                case ILOpcode.STLOC:
                {
                    ushort src = evalStack.Pop();
                    ir.Instructions.Add(new IRInstruction(IROpcode.STLOC)
                    {
                        Ret = (ushort)ilInst.Operand,  // 局部变量索引
                        Op1 = src
                    });
                    break;
                }

                case ILOpcode.ADD:
                case ILOpcode.SUB:
                case ILOpcode.MUL:
                {
                    ushort op2Slot = evalStack.Pop();
                    ushort op1Slot = evalStack.Pop();

                    // 结果复用 op1 的槽位（与 HybridCLR 一致的优化）
                    evalStack.Push(op1Slot);

                    IROpcode irOp = ilInst.Opcode switch
                    {
                        ILOpcode.ADD => IROpcode.ADD_I4,
                        ILOpcode.SUB => IROpcode.SUB_I4,
                        ILOpcode.MUL => IROpcode.MUL_I4,
                        _ => throw new Exception()
                    };

                    ir.Instructions.Add(new IRInstruction(irOp)
                    {
                        Ret = op1Slot,
                        Op1 = op1Slot,
                        Op2 = op2Slot
                    });
                    break;
                }

                case ILOpcode.CALL:
                {
                    // operand 编码: 高16位=参数个数, 低16位=方法索引
                    int argCount = ilInst.Operand >> 16;
                    int methodIdx = ilInst.Operand & 0xFFFF;

                    ushort firstArg = 0;
                    if (argCount > 0)
                    {
                        // 弹出参数（注意栈是 LIFO，需要倒序收集）
                        var argSlots = new ushort[argCount];
                        for (int i = argCount - 1; i >= 0; i--)
                            argSlots[i] = evalStack.Pop();
                        firstArg = argSlots[0];
                    }

                    // 分配返回值槽位
                    ushort retSlot = (ushort)nextStackSlot++;
                    evalStack.Push(retSlot);

                    ir.Instructions.Add(new IRInstruction(IROpcode.CALL)
                    {
                        Ret = retSlot,
                        Op1 = firstArg,
                        Imm = methodIdx
                    });
                    break;
                }

                case ILOpcode.RET:
                {
                    ushort src = evalStack.Pop();
                    ir.Instructions.Add(new IRInstruction(IROpcode.RET)
                    {
                        Ret = src
                    });
                    break;
                }

                default:
                    throw new Exception($"Unknown IL opcode: {ilInst.Opcode}");
            }
        }

        ir.LocalVarSize = nextStackSlot;
        return ir;
    }
}

// ============================================================================
// 第五部分：寄存器解释器
// ============================================================================
// 对应 HybridCLR interpreter 模块 (Interpreter::Execute)
// 核心：一个 switch 循环，逐条执行 IR 指令

static class Interpreter
{
    /// <summary>
    /// 解释执行 IR 方法体
    /// </summary>
    public static int Execute(IRMethodBody ir, int[] args)
    {
        // 分配局部变量空间（参数 + 局部变量 + 栈槽位）
        // 这就是 HybridCLR 中的 localVarBase
        int totalSize = Math.Max(ir.LocalVarSize, ir.ArgCount + ir.LocalCount + 8);
        int[] localVarBase = new int[totalSize];

        // 初始化参数
        for (int i = 0; i < ir.ArgCount && i < args.Length; i++)
            localVarBase[i] = args[i];

        // 局部变量已默认为 0

        // 坑4: 真实 HybridCLR 中 CALL 指令处理不同签名的方法非常复杂
        // 需要大量 instinct 函数（原生实现）来处理常见签名，避免解释器开销
        for (int i = 0; i < ir.Instructions.Count; i++)
        {
            var inst = ir.Instructions[i];
            switch (inst.Opcode)
            {
                case IROpcode.NOP:
                    break;

                case IROpcode.LDC_I4:
                    localVarBase[inst.Ret] = inst.Imm;
                    break;

                case IROpcode.LDARG:
                    localVarBase[inst.Ret] = localVarBase[inst.Imm];
                    break;

                case IROpcode.LDLOC:
                    // local 区域紧跟在 arg 区域之后
                    localVarBase[inst.Ret] = localVarBase[ir.ArgCount + inst.Imm];
                    break;

                case IROpcode.STLOC:
                    localVarBase[ir.ArgCount + inst.Ret] = localVarBase[inst.Op1];
                    break;

                case IROpcode.ADD_I4:
                    localVarBase[inst.Ret] = localVarBase[inst.Op1] + localVarBase[inst.Op2];
                    break;

                case IROpcode.SUB_I4:
                    localVarBase[inst.Ret] = localVarBase[inst.Op1] - localVarBase[inst.Op2];
                    break;

                case IROpcode.MUL_I4:
                    localVarBase[inst.Ret] = localVarBase[inst.Op1] * localVarBase[inst.Op2];
                    break;

                case IROpcode.CALL:
                {
                    // 调用另一个方法
                    int methodIdx = inst.Imm;
                    var targetMethod = MethodRegistry.Methods[methodIdx];

                    // 坑5: 调用约定匹配是真实实现中最大的坑之一
                    // 不同平台、不同参数个数的调用约定不同
                    // 简化：我们只传第一个参数（demo 足够）
                    int[] callArgs = new int[targetMethod.ArgCount];
                    for (int j = 0; j < targetMethod.ArgCount; j++)
                        callArgs[j] = localVarBase[inst.Op1 + j];

                    if (targetMethod.IsInterpreted)
                    {
                        // 坑6: 递归调用解释器。真实 HybridCLR 中 IR 会被缓存
                        // 不会每次调用都重新 transform
                        if (targetMethod.IRBody == null)
                        {
                            targetMethod.IRBody = ILToIRTransform.Transform(targetMethod.ILBody);
                        }
                        localVarBase[inst.Ret] = Execute(targetMethod.IRBody, callArgs);
                    }
                    else
                    {
                        // AOT 方法：直接调用原生函数指针
                        localVarBase[inst.Ret] = targetMethod.MethodPointer!(callArgs, targetMethod);
                    }
                    break;
                }

                case IROpcode.RET:
                    return localVarBase[inst.Ret];

                default:
                    throw new Exception($"Unknown IR opcode: {inst.Opcode}");
            }
        }

        // 坑7: 如果没有 RET 指令会走到这里，真实实现应该报错
        throw new Exception("Method body without RET instruction");
    }

    /// <summary>
    /// 解释器入口函数（被设置为 MethodInfo.MethodPointer）
    ///
    /// 当 AOT 代码通过 MethodInfo 调用热更方法时，
    /// MethodPointer 被设置为这个函数，从而进入解释器。
    /// 这就是 HybridCLR 实现函数指针重定向的核心机制。
    /// </summary>
    public static int Entry(int[] args, MethodInfo method)
    {
        // 懒加载：首次调用时 transform IL → IR
        // 坑8: 真实 HybridCLR 中需要线程安全地做懒加载
        // 多线程同时首次调用同一个方法会导致竞态条件
        if (method.IRBody == null)
        {
            method.IRBody = ILToIRTransform.Transform(method.ILBody);
        }

        return Execute(method.IRBody, args);
    }
}

// ============================================================================
// 第六部分：演示主程序
// ============================================================================

class Program
{
    // AOT 原生函数：计算平方
    static int NativeSquare(int[] args, MethodInfo method)
    {
        int x = args[0];
        int result = x * x;
        Console.WriteLine($"  [AOT] NativeSquare({x}) = {result}");
        return result;
    }

    // 构造热更方法 IL: int Compute(int a, int b, int c) => (a + b) * c
    static ILMethodBody MakeComputeIL()
    {
        return new ILMethodBody
        {
            ArgCount = 3,
            LocalCount = 0,
            MaxStack = 2,
            Instructions = new List<ILInstruction>
            {
                new(ILOpcode.LDARG, 0),
                new(ILOpcode.LDARG, 1),
                new(ILOpcode.ADD,   0),
                new(ILOpcode.LDARG, 2),
                new(ILOpcode.MUL,   0),
                new(ILOpcode.RET,   0),
            }
        };
    }

    // 构造热更方法 IL: int ComputeWithLocals(int a, int b) {
    //   int sum = a + b; int result = sum * 2; return result; }
    static ILMethodBody MakeComputeWithLocalsIL()
    {
        return new ILMethodBody
        {
            ArgCount = 2,
            LocalCount = 2,  // sum, result
            MaxStack = 2,
            Instructions = new List<ILInstruction>
            {
                new(ILOpcode.LDARG, 0),    // push a
                new(ILOpcode.LDARG, 1),    // push b
                new(ILOpcode.ADD,   0),    // push a+b
                new(ILOpcode.STLOC, 0),    // sum = a+b
                new(ILOpcode.LDLOC, 0),    // push sum
                new(ILOpcode.LDC_I4, 2),   // push 2
                new(ILOpcode.MUL,   0),    // push sum*2
                new(ILOpcode.STLOC, 1),    // result = sum*2
                new(ILOpcode.LDLOC, 1),    // push result
                new(ILOpcode.RET,   0),    // return result
            }
        };
    }

    // 构造热更方法 IL: int CallAOTMethod(int a, int b) => Square(a + b)
    static ILMethodBody MakeCallAOTMethodIL()
    {
        // CALL operand: 高16位=参数个数(1), 低16位=方法索引(0=NativeSquare)
        int callOperand = (1 << 16) | 0;
        return new ILMethodBody
        {
            ArgCount = 2,
            LocalCount = 0,
            MaxStack = 2,
            Instructions = new List<ILInstruction>
            {
                new(ILOpcode.LDARG, 0),
                new(ILOpcode.LDARG, 1),
                new(ILOpcode.ADD,   0),
                new(ILOpcode.CALL,  callOperand),
                new(ILOpcode.RET,   0),
            }
        };
    }

    static void Separator(string title)
    {
        Console.WriteLine("\n════════════════════════════════════════════════════");
        Console.WriteLine($"  {title}");
        Console.WriteLine("════════════════════════════════════════════════════");
    }

    static void PrintIR(IRMethodBody ir)
    {
        Console.WriteLine($"    IR 指令数: {ir.Instructions.Count}");
        Console.WriteLine($"    localVarSize: {ir.LocalVarSize}");
        Console.WriteLine("    IR 指令列表:");
        for (int i = 0; i < ir.Instructions.Count; i++)
        {
            var inst = ir.Instructions[i];
            string s = $"      [{i}] ";
            switch (inst.Opcode)
            {
                case IROpcode.LDC_I4: s += $"LDC   ret={inst.Ret} imm={inst.Imm}"; break;
                case IROpcode.LDARG:  s += $"LDARG ret={inst.Ret} arg[{inst.Imm}]"; break;
                case IROpcode.LDLOC:  s += $"LDLOC ret={inst.Ret} local[{inst.Imm}]"; break;
                case IROpcode.STLOC:  s += $"STLOC local[{inst.Ret}] = op1={inst.Op1}"; break;
                case IROpcode.ADD_I4: s += $"ADD   ret={inst.Ret} op1={inst.Op1} op2={inst.Op2}"; break;
                case IROpcode.SUB_I4: s += $"SUB   ret={inst.Ret} op1={inst.Op1} op2={inst.Op2}"; break;
                case IROpcode.MUL_I4: s += $"MUL   ret={inst.Ret} op1={inst.Op1} op2={inst.Op2}"; break;
                case IROpcode.CALL:   s += $"CALL  ret={inst.Ret} method[{inst.Imm}] argStart={inst.Op1}"; break;
                case IROpcode.RET:    s += $"RET   src={inst.Ret}"; break;
                default: s += "???"; break;
            }
            Console.WriteLine(s);
        }
    }

    static void Main()
    {
        // ====================================================================
        // 步骤 1: 初始化 AOT 元数据
        // ====================================================================
        Separator("步骤 1: 初始化 AOT 元数据 (模拟打包阶段)");
        var meta = GlobalMetadata.Instance;
        meta.RegisterAOTImage("GameAssembly.dll");
        Console.WriteLine("  AOT image 注册完成 (image ID = 0)");

        var aotMethod = MethodRegistry.RegisterAOTMethod("Square", NativeSquare, 1);
        Console.WriteLine($"  AOT 方法注册: Square -> NativeSquare (原生代码)");
        Console.WriteLine($"    方法名索引: 0x{aotMethod.NameIndex:X}");
        Console.WriteLine($"    isInterpreter: {MetadataIndex.IsInterpreter(aotMethod.NameIndex)}");

        // ====================================================================
        // 步骤 2: 模拟加载热更 DLL
        // ====================================================================
        Separator("步骤 2: 加载热更 DLL (模拟 Assembly.Load)");
        ushort hotImageId = meta.RegisterInterpreterImage("HotUpdate.dll");
        Console.WriteLine($"  热更 image 注册完成 (image ID = {hotImageId})");

        var computeIL = MakeComputeIL();
        var localsIL = MakeComputeWithLocalsIL();
        var callAotIL = MakeCallAOTMethodIL();

        var hotMethod1 = MethodRegistry.RegisterInterpreterMethod(hotImageId, "Compute", computeIL, 3);
        var hotMethod2 = MethodRegistry.RegisterInterpreterMethod(hotImageId, "ComputeWithLocals", localsIL, 2);
        var hotMethod3 = MethodRegistry.RegisterInterpreterMethod(hotImageId, "CallAOTMethod", callAotIL, 2);

        Console.WriteLine($"  热更方法注册: Compute (image ID = {hotImageId})");
        Console.WriteLine($"  热更方法注册: ComputeWithLocals (image ID = {hotImageId})");
        Console.WriteLine($"  热更方法注册: CallAOTMethod (image ID = {hotImageId})");

        // 验证 Image ID 分段方案
        Console.WriteLine("\n  验证 Image ID 分段方案:");
        Console.WriteLine($"    Compute 方法名索引: 0x{hotMethod1.NameIndex:X}");
        Console.WriteLine($"      -> image ID: {MetadataIndex.GetImageId(hotMethod1.NameIndex)}");
        Console.WriteLine($"      -> local idx: {MetadataIndex.GetLocalIndex(hotMethod1.NameIndex)}");
        Console.WriteLine($"      -> is interpreter: {MetadataIndex.IsInterpreter(hotMethod1.NameIndex)}");

        // ====================================================================
        // 步骤 3: Transform (IL → 寄存器 IR)
        // ====================================================================
        Separator("步骤 3: Transform (IL → 寄存器 IR)");

        Console.WriteLine("\n  方法: Compute(a, b, c) => (a + b) * c");
        Console.WriteLine("  IL 指令 (基于栈):");
        for (int i = 0; i < computeIL.Instructions.Count; i++)
        {
            var il = computeIL.Instructions[i];
            Console.WriteLine($"    [{i}] {il.Opcode}" + (il.Operand != 0 ? $" {il.Operand}" : ""));
        }

        hotMethod1.IRBody = ILToIRTransform.Transform(computeIL);
        Console.WriteLine("\n  转换后的 IR 指令 (基于寄存器):");
        PrintIR(hotMethod1.IRBody);

        // 对比 IL 和 IR
        Console.WriteLine($"\n  指令数对比: IL={computeIL.Instructions.Count}, IR={hotMethod1.IRBody.Instructions.Count}");
        Console.WriteLine("  (IR 不会更少，但每条指令做更多工作，无需压栈弹栈)");

        // ====================================================================
        // 步骤 4: MethodInfo 函数指针重定向
        // ====================================================================
        Separator("步骤 4: MethodInfo 函数指针重定向");

        hotMethod1.MethodPointer = Interpreter.Entry;
        hotMethod2.MethodPointer = Interpreter.Entry;
        hotMethod3.MethodPointer = Interpreter.Entry;

        Console.WriteLine("  Compute.MethodPointer         -> Interpreter.Entry");
        Console.WriteLine("  ComputeWithLocals.MethodPointer -> Interpreter.Entry");
        Console.WriteLine("  CallAOTMethod.MethodPointer    -> Interpreter.Entry");
        Console.WriteLine("  (AOT 代码通过 MethodInfo 调用热更方法 → 进入解释器)");

        // ====================================================================
        // 步骤 5: 执行！
        // ====================================================================
        Separator("步骤 5: 执行热更方法");

        // 测试 1: Compute(3, 4, 5) = (3+4)*5 = 35
        Console.WriteLine("\n  测试 1: Compute(3, 4, 5) — 期望: (3+4)*5 = 35");
        int ret1 = hotMethod1.MethodPointer!(new int[] { 3, 4, 5 }, hotMethod1);
        Console.WriteLine($"  结果: {ret1} {(ret1 == 35 ? "[PASS]" : "[FAIL] (期望 35)")}\n");

        // 测试 2: Compute(10, 20, 3) = (10+20)*3 = 90
        Console.WriteLine("  测试 2: Compute(10, 20, 3) — 期望: (10+20)*3 = 90");
        int ret2 = hotMethod1.MethodPointer!(new int[] { 10, 20, 3 }, hotMethod1);
        Console.WriteLine($"  结果: {ret2} {(ret2 == 90 ? "[PASS]" : "[FAIL] (期望 90)")}\n");

        // 测试 3: ComputeWithLocals(5, 3) = (5+3)*2 = 16
        Console.WriteLine("  测试 3: ComputeWithLocals(5, 3) — 期望: (5+3)*2 = 16");
        int ret3 = hotMethod2.MethodPointer!(new int[] { 5, 3 }, hotMethod2);
        Console.WriteLine($"  结果: {ret3} {(ret3 == 16 ? "[PASS]" : "[FAIL] (期望 16)")}\n");

        // 测试 4: CallAOTMethod(3, 4) = Square(3+4) = Square(7) = 49
        // 演示：热更代码中调用 AOT 方法
        Console.WriteLine("  测试 4: CallAOTMethod(3, 4) — 期望: Square(3+4) = 49");
        Console.WriteLine("  (热更代码 → 解释器 → AOT 原生代码)");
        int ret4 = hotMethod3.MethodPointer!(new int[] { 3, 4 }, hotMethod3);
        Console.WriteLine($"  结果: {ret4} {(ret4 == 49 ? "[PASS]" : "[FAIL] (期望 49)")}\n");

        // ====================================================================
        // 步骤 6: 验证元数据 Hook
        // ====================================================================
        Separator("步骤 6: 验证元数据 Hook 模式");

        string aotName = meta.GetMethodNameFromIndex(aotMethod.NameIndex);
        string hotName = meta.GetMethodNameFromIndex(hotMethod1.NameIndex);

        Console.WriteLine($"  AOT 方法名查询: index=0x{aotMethod.NameIndex:X} -> \"{aotName}\" [AOT]");
        Console.WriteLine($"  热更方法名查询: index=0x{hotMethod1.NameIndex:X} -> \"{hotName}\" [Interpreter]");

        Console.WriteLine(@"
  Hook 模式工作原理:
    string GetMethodNameFromIndex(uint index) {
        if (IsInterpreter(index))         // ← 检查 ID 高位
            return interpreterStrings[...]; // ← 热更路径
        return aotStrings[...];             // ← AOT 路径（原始逻辑不变）
    }
");

        // ====================================================================
        // 总结
        // ====================================================================
        Separator("总结");
        Console.WriteLine(@"
  HybridCLR 最小实现演示了以下核心机制:

  1. Image ID 分段方案
     - AOT 元数据 ID 高位 = 0, Interpreter 元数据 ID 高位 > 0
     - 一行代码区分: IsInterpreter(index)

  2. Hook 模式
     - 在元数据访问函数中插入 if (IsInterpreter) 分支
     - AOT 路径不变, Interpreter 路径走 HybridCLR 模块
     - 对 il2cpp 源码改动极小 (几十处 hook)

  3. IL → 寄存器 IR Transform
     - 模拟求值栈, 将栈操作转换为寄存器操作
     - 类型在转换时确定, 避免运行时类型判断

  4. 寄存器解释器
     - switch-case 循环执行 IR 指令
     - 通过 localVarBase 统一管理参数、局部变量、栈空间

  5. MethodInfo 函数指针重定向
     - 热更方法的 MethodPointer 指向 Interpreter.Entry
     - 所有调用路径都通过 MethodInfo 跳转

  6. 双向调用
     - 测试 4 演示了: 热更代码(解释器) → AOT 代码(原生)
     - 反向也成立: AOT 代码 → 热更代码(通过 MethodInfo)
");
    }
}
