# HybridCLR 对 il2cpp 的核心改动原理分析

> 本文档系统梳理 HybridCLR（原 huatuo）对 Unity il2cpp 运行时所做的核心改动，
> 从问题出发，逐层拆解技术方案，帮助读者建立完整的理解框架。

---

## 目录

1. [背景：il2cpp 为什么不能热更新](#1-背景il2cpp-为什么不能热更新)
2. [HybridCLR 的核心思路](#2-hybridclr-的核心思路)
3. [四大核心改动](#3-四大核心改动)
4. [泛型问题与解决方案](#4-泛型问题与解决方案)
5. [作者的关键思维实验](#5-作者的关键思维实验)
6. [整体架构图](#6-整体架构图)
7. [与其他热更方案的对比](#7-与其他热更方案的对比)
8. [参考资料](#8-参考资料)

---

## 1. 背景：il2cpp 为什么不能热更新

### 1.1 il2cpp 工作流程

```
C# 源码 → (Mono编译器) → IL中间语言 → (il2cpp AOT编译器) → C++代码 → (平台C++编译器) → 机器码
```

### 1.2 il2cpp 的两个组成部分

| 组件 | 职责 |
|------|------|
| **AOT 编译器** | 将 IL 中间语言转成 C++ 文件 |
| **运行时库 (VM)** | 垃圾回收(GC)、线程管理、托管数据操作等辅助服务 |

### 1.3 为什么选择转成 C++ 而不是用 VM 直接执行？

- **运行速度快**：静态编译的 C++ 机器码远快于 VM 解释执行
- **跨平台成本低**：利用各平台现成的 C++ 编译器，不需要为每个平台实现单独的 VM
- **内存管理仍遵循 C# 标准**：虽然代码变成了静态 C++，但 GC 等仍由 il2cpp VM 管理

### 1.4 不能热更新的根本原因

- **纯静态 AOT**：所有代码在打包时已编译成机器码，运行时没有 IL 代码
- **不支持运行时加载 DLL**：没有动态加载 assembly 的能力
- **丢失原始 IL 信息**：IL→C++ 转换后，原始 IL 函数体信息丢失，无法在运行时重新实例化泛型

---

## 2. HybridCLR 的核心思路

### 一句话总结

> 把 il2cpp 从"纯 AOT 运行时"改造为"AOT + Interpreter 混合运行时"。

### 灵感来源

来自 **mono 的混合执行模式**。mono 也有 AOT + JIT 解释器的混合模式。
il2cpp 相当于 mono 的 AOT 部分，HybridCLR 补上了缺失的 Interpreter 部分，
两者组合起来就是一个"完整的 mono"。

```
           ┌──────────────────────────────────┐
           │        il2cpp Runtime             │
           │  ┌─────────────┐ ┌──────────────┐│
  AOT代码 →│  │  AOT 模块    │ │ Interpreter  ││← 热更DLL
           │  │ (原有il2cpp) │ │ (HybridCLR)  ││
           │  └─────────────┘ └──────────────┘│
           │         统一的元数据管理           │
           └──────────────────────────────────┘
```

---

## 3. 四大核心改动

### 3.1 元数据解析库（Metadata Parsing）

**做了什么**：用 C++ 实现了一个完整的 DLL（PE 格式）解析器，能在运行时解析 ECMA-335 标准的 .NET DLL 文件。

**为什么需要**：il2cpp 原本在打包时就把所有元数据序列化到了 `global-metadata.dat` 中，运行时没有解析 DLL 的能力。

**技术细节**：
- 按照 ECMA-335 规范解析 PE 头、metadata tables、方法体（MethodBody）
- 解析出每个 table 的起始位置、row count、字段偏移和大小
- 使用大量宏来简化 table row 的定义和解析

```cpp
// 宏定义示例
TABLE2(GenericParamConstraint, TableType::GENERICPARAMCONSTRAINT, owner, constraint)
TABLE3(MemberRef, TableType::MEMBERREF, classIdx, name, signature)
TABLE1(StandAloneSig, TableType::STANDALONESIG, signature)
```

### 3.2 元数据动态注册（Metadata Registration）—— 最关键的改动

这是 HybridCLR 对 il2cpp 源码做的**最核心的修改**，大约改了几百行代码。

#### 3.2.1 问题分析

il2cpp 的所有元数据在 `global-metadata.dat` 中统一管理，使用统一的 ID 空间。运行时通过 ID 查找元数据。

不能直接修改 `global-metadata.dat` 的原因：
- 元数据间大量使用 ID 互相引用，改一处可能引发连锁错误
- 有些数据项没有文档，无法确定实际用途
- 运行时动态加载新 DLL 时重新计算 `global-metadata.dat` 成本高昂
- il2cpp 的元数据管理不支持二次加载

#### 3.2.2 核心技巧：Image ID 分段方案

```
元数据 ID (32位)
┌──────────────┬──────────────────┐
│  高位: image ID  │  低位: 实际 ID    │
└──────────────┴──────────────────┘

  image ID = 0  →  AOT 元数据（原始 global-metadata.dat）
  image ID = N  →  第 N 个动态加载的 DLL 的元数据
```

通过检查 ID 的高位就能判断这是 AOT 元数据还是解释器元数据。

#### 3.2.3 Hook 模式：拦截几十处元数据访问函数

在 il2cpp 中所有元数据访问的底层函数中插入 hook，模式统一：

```cpp
// 原始 il2cpp 函数示例
const char* il2cpp::vm::GlobalMetadata::GetStringFromIndex(StringIndex index)
{
    // ==={{ hybridclr  ← 插入的 hook
    if (hybridclr::metadata::IsInterpreterIndex(index))
    {
        return hybridclr::metadata::MetadataModule::GetStringFromEncodeIndex(index);
    }
    // ===}} hybridclr
    
    // 原始逻辑不变
    const char* strings = MetadataOffset<const char*>(
        s_GlobalMetadata, s_GlobalMetadataHeader->stringOffset, index);
    return strings;
}
```

**设计原则**：
- AOT 元数据走原路径，行为完全不变
- Interpreter 元数据走 HybridCLR 路径
- 尽量不修改原始逻辑，只插入 hook 分支
- 改动量小（几十处），容易保证正确性

#### 3.2.4 MethodInfo 函数指针重定向

il2cpp 的 `MethodInfo` 结构体中保存了运行时实际执行的函数指针。

```
对于动态加载的函数：
  MethodInfo.methodPointer → 指向 Interpreter::Execute
  
当任何代码（AOT或热更）调用这个函数时：
  → 获取 MethodInfo → 获取 methodPointer → 跳转到解释器执行
```

**为什么能保证所有调用路径都能到达解释器？**
- AOT 代码不可能直接调用动态加载的函数（编译时不存在）
- 运行时没有其他地方保存函数指针
- 要调用动态加载的函数，必须通过 MethodInfo 获取函数指针
- 所以所有调用一定会走到解释器

### 3.3 IL → 寄存器指令转换（Transform/Compiler）

**做了什么**：将基于栈的 IL 指令转换为基于寄存器的自定义指令集。

**核心代码位置**：`hybridclr/transform/Transform.cpp` 中的 `HiTransform::Transform` 函数。

#### 3.3.1 为什么不用 IL 直接解释执行？

| 问题 | IL（基于栈） | HybridCLR IR（基于寄存器） |
|------|------------|----------------------|
| **指令数** | `a=b+c` 需要4条指令（ld b, ld c, add, st a） | 1条指令 |
| **类型不确定** | `add` 可能是 int/long/float/double，运行时需判断 | `Add_i4` / `Add_f8` 类型明确 |
| **Token Resolve** | 每次执行都要 resolve token（开销大） | 编译时一次性 resolve |

#### 3.3.2 IR 指令定义

```cpp
// 基础指令结构
struct IRCommon {
    HiOpcodeEnum type;  // 指令ID
};

// add int, int -> int 对应的寄存器指令
struct IRBinOpVarVarVar_Add_i4 : IRCommon {
    uint16_t ret;   // 计算结果对应的栈位置
    uint16_t op1;   // 操作数1对应的栈位置
    uint16_t op2;   // 操作数2对应的栈位置
};
```

#### 3.3.3 转换过程

1. 构建 BasicBlock（基本块）
2. 模拟 IL 执行栈，跟踪每个栈位置的数据类型
3. 一对一地将 IL 指令转换为寄存器指令，根据操作数类型选择具体指令

```cpp
// add 指令转换示例（简化）
case OpcodeValue::ADD: {
    EvalStackVarInfo& op1 = evalStack[evalStackTop - 2];
    EvalStackVarInfo& op2 = evalStack[evalStackTop - 1];
    
    if (op1是I4 && op2是I4) {
        ir->type = BinOpVarVarVar_Add_i4;  // int + int
    } else if (op1是I8 && op2是I8) {
        ir->type = BinOpVarVarVar_Add_i8;  // long + long
    } else if (op1是R4 && op2是R4) {
        ir->type = BinOpVarVarVar_Add_f4;  // float + float
    }
    // 设置 ret, op1, op2 偏移
    PopStack();
    AddInst(ir);
    ip++;
    continue;
}
```

### 3.4 寄存器解释器（Interpreter）

**做了什么**：实现了一个基于寄存器指令集的解释器。

**核心代码位置**：`hybridclr/interpreter/Interpreter_Execute.cpp` 中的 `Interpreter::Execute` 函数。

#### 3.4.1 执行逻辑

```cpp
// 简化的解释器执行逻辑
while (true) {
    switch (*ip) {
        case HiOpcodeEnum::BinOpVarVarVar_Add_i4: {
            uint16_t ret  = *(uint16_t*)(ip + 2);
            uint16_t op1  = *(uint16_t*)(ip + 4);
            uint16_t op2  = *(uint16_t*)(ip + 6);
            *(int32_t*)(localVarBase + ret) = 
                *(int32_t*)(localVarBase + op1) + *(int32_t*)(localVarBase + op2);
            ip += 8;
            continue;
        }
        // ... 其他几百条指令
    }
}
```

#### 3.4.2 关键设计点

- `localVarBase` 是局部变量基址指针，所有寄存器操作都通过偏移量访问
- 指令紧凑编码，减少内存占用
- 大量 **instinct 函数**：对常用操作（如字符串操作、数组访问）提供原生实现，避免解释器开销

#### 3.4.3 GC 与多线程

- **GC**：使用 `il2cpp::vm::Object::New` 分配对象，复用 il2cpp 原有 GC 机制
- **多线程**：解释器代码是普通 C++ 代码，遵循常规多线程规范即可正常工作
- **async**：异步只是语法糖，只需解决其中产生的 AOT 泛型实例化问题

---

## 4. 泛型问题与解决方案

### 4.1 问题

il2cpp 是 AOT 运行时，泛型类型在编译时必须确定。比如 AOT 中只实例化了 `List<int>` 和 `List<string>`，
热更代码中写 `List<MyHotUpdateStruct>` 就会崩溃。

### 4.2 技术 1：泛型共享（Generic Sharing）

- 利用 il2cpp 自身的泛型共享机制
- 对于引用类型泛型参数，可以共享同一个实现（引用类型都是指针大小）
- **局限**：值类型不能共享，`List<热更值类型>` 无法工作
- **优点**：节约代码大小
- **缺点**：极大伤害泛型函数性能

### 4.3 技术 2：补充元数据（Supplementary Metadata）—— HybridCLR 独创

**核心思路**：AOT 编译后丢失了原始 IL 函数体，但如果我们在运行时把原始 IL 函数体"补充"回去，
就能在运行时实例化任意泛型。

**工作流程**：

```
打包阶段：
  AOT.dll → il2cpp 编译 → C++ → 机器码（丢失IL）
  AOT.dll → 额外保存（保留完整IL）

运行时：
  热更代码需要 List<HotStruct>.Add()
  → 从补充元数据中获取 List<T>.Add 的 IL
  → Transform 转换为寄存器指令
  → Interpreter 解释执行
```

**关键 API**：

```csharp
// 运行时加载补充元数据
HybridCLR.RuntimeApi.LoadMetadataForAOTAssembly(typeof(AOTAssembly).Assembly, mode);
```

---

## 5. 作者的关键思维实验

在动手实现前，作者通过几个思维实验验证了可行性：

### 5.1 GC 安全性

> il2cpp 生成的 C++ 代码也不过是调用 `il2cpp::vm::Object::New` 等函数，
> HybridCLR 解释器也是 C++ 代码，用同样的方式管理内存，当然也能正确工作。

### 5.2 多线程安全

> il2cpp 生成的代码在多线程下能正常工作，解释器代码只要遵循常规多线程规范也能正确工作。

### 5.3 调用路径完整性

> AOT 代码不可能直接调用动态加载的函数；运行时所有调用都通过 MethodInfo 函数指针；
> 所以只要把指针指向解释器，所有调用都能到达。

### 5.4 元数据 Hook 可行性

> 修改所有元数据访问的底层函数，检查被访问的元数据的类型：
> - 如果是 AOT 元数据，保持之前的调用
> - 如果来自动态加载，跳转到 HybridCLR 的元数据管理模块
> 
> 通过 Image ID 分段技巧区分 AOT 和 Interpreter 元数据。

---

## 6. 整体架构图

```
┌─────────────────────────────────────────────────────┐
│                   il2cpp Runtime                     │
│                                                      │
│  ┌─────────────┐         ┌──────────────────────┐   │
│  │  AOT 模块    │         │   HybridCLR 模块      │   │
│  │ (原始il2cpp) │         │                      │   │
│  │             │         │ ┌──────────────────┐ │   │
│  │ C++机器码    │         │ │ Metadata解析库    │ │   │  ← 运行时解析DLL
│  │ 直接执行     │         │ │ (C++ PE解析器)    │ │   │
│  │             │         │ └──────────────────┘ │   │
│  │             │         │ ┌──────────────────┐ │   │
│  │             │         │ │ 元数据动态注册    │ │   │  ← Image ID分段 + Hook
│  │             │         │ │ (修改~几十处)     │ │   │
│  │             │         │ └──────────────────┘ │   │
│  │             │         │ ┌──────────────────┐ │   │
│  │             │         │ │ Transform编译器   │ │   │  ← IL→寄存器指令
│  │             │         │ │ (HiTransform)    │ │   │
│  │             │         │ └──────────────────┘ │   │
│  │             │         │ ┌──────────────────┐ │   │
│  │             │         │ │ 寄存器解释器      │ │   │  ← switch执行
│  │             │         │ │ (Interpreter)    │ │   │
│  │             │         │ └──────────────────┘ │   │
│  └─────────────┘         └──────────────────────┘   │
│                                                      │
│  ┌──────────────────────────────────────────────┐   │
│  │         统一的元数据管理 (GlobalMetadata)      │   │
│  │  AOT元数据 (image ID=0) │ 热更元数据 (ID=N)  │   │
│  └──────────────────────────────────────────────┘   │
│                                                      │
│  ┌──────────────────────────────────────────────┐   │
│  │     GC / 线程 / 反射 (原始il2cpp，未修改)      │   │
│  └──────────────────────────────────────────────┘   │
└─────────────────────────────────────────────────────┘
```

---

## 7. 与其他热更方案的对比

| 维度 | HybridCLR | xLua/ToLua | ILRuntime |
|------|-----------|------------|-----------|
| **执行方式** | AOT+解释器混合 | Lua虚拟机 | 独立IL虚拟机 |
| **类型系统** | 与AOT完全统一 | 完全不同的类型系统 | 假类型，需适配器 |
| **与AOT交互** | il2cpp内部交互，零成本 | 跨语言交互，高开销 | 跨虚拟机交互，有开销 |
| **内存效率** | 等同AOT类型 | 额外Lua VM内存 | 假类型占数倍空间 |
| **C#特性支持** | 完整（反射、多线程等） | 仅Lua特性 | 有大量限制 |
| **开发成本** | 近乎零侵入 | 需维护双语言 | 需适配器和规避规则 |

---

## 8. 参考资料

- [HybridCLR GitHub 仓库](https://github.com/focus-creative-games/hybridclr)
- [HybridCLR 官方文档](https://www.hybridclr.cn)
- [HybridCLR 源码结构及调试](https://www.hybridclr.cn/docs/basic/sourceinspect)
- [HybridCLR 技术原理剖析（作者博客）](https://hybridclr.doc.code-philosophy.com/blog/principle)
- [HybridCLR 源码赏析 | frog's Blog](https://frog-game.github.io/posts/read/hybridclr-yuanmayuedu)
- [Unity Discussions 介绍帖](https://discussions.unity.com/t/we-implements-a-excellent-hybrid-execution-mode-clr-on-il2cpp/887706)
