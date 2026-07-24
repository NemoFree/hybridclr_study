# HybridCLR 最小实现踩坑指南

> 本文档梳理在实现 HybridCLR 核心机制时遇到的关键坑点和注意事项。
> 按 HybridCLR 的四大模块组织，每个坑都标注了严重程度。

---

## 目录

- [元数据模块的坑](#元数据模块的坑)
- [Transform 模块的坑](#transform-模块的坑)
- [解释器模块的坑](#解释器模块的坑)
- [函数指针重定向的坑](#函数指针重定向的坑)
- [泛型相关的坑](#泛型相关的坑)
- [工程化坑](#工程化坑)

---

## 元数据模块的坑

### 坑1：Image ID 编码空间不足 [!!!]

**问题**：我们的 demo 用 16 位存 imageId，16 位存 localIndex。如果动态加载超过 65535 个 DLL，或者单个 DLL 的元数据项超过 65535 个，就会溢出。

**真实情况**：HybridCLR 实际使用的编码比这复杂得多。它不是简单的固定分段，而是根据实际 AOT 元数据的 ID 范围动态调整分段位宽。实际项目中 `global-metadata.dat` 中的 ID 最大也不过几十万级别，所以低位足够宽。

**建议**：理解原理时用固定分段即可，生产实现需要动态计算分段位宽。

### 坑2：Hook 遗漏导致崩溃 [!!!]

**问题**：il2cpp 中有几十处元数据访问函数。如果漏 hook 了一个，当解释器元数据走到这个函数时，会用 AOT 逻辑去查 Interpreter 的 ID，导致越界访问或返回错误数据。

**真实情况**：这是 HybridCLR 开发中最容易出 bug 的地方。作者需要逐一审查 il2cpp 中所有元数据访问路径。

**建议**：开发时应该用自动化工具扫描 il2cpp 源码中所有访问 `global-metadata.dat` 的函数，确保每个都插入了 hook。

### 坑3：元数据 ID 冲突 [!!]

**问题**：如果 AOT 元数据的 ID 本身就很大（超过了低位能表示的范围），`IsInterpreterIndex` 会误判。

**真实情况**：HybridCLR 作者观察了实际项目生成的 `global-metadata.dat`，发现这些 ID 值都较小（几十万级别），所以低位足够宽。但这不是一个理论上完备的方案，依赖于实际数据特征。

**建议**：如果 AOT 项目非常大（元数据项超过百万），需要重新评估分段位宽。

---

## Transform 模块的坑

### 坑4：求值栈类型追踪不准确 [!!!]

**问题**：我们的 demo 只处理 int32 类型。真实 IL 中，`add` 指令可能是 int+int、long+long、float+float、double+double，甚至 int+long（需要隐式转换）。如果类型追踪错误，会生成错误的 IR 指令。

**真实情况**：HybridCLR 在 transform 时维护了一个 `EvalStackVarInfo` 结构，记录每个栈位置的 `reduceType`（I4/I8/R4/R8/Ref 等）。转换 `add` 时需要检查两个操作数的类型，决定生成 `Add_i4`、`Add_i8`、`Add_f4` 还是 `Add_f8`，必要时还需要插入类型转换指令。

**代码示例**（HybridCLR 真实代码的简化）：
```cpp
case OpcodeValue::ADD: {
    EvalStackVarInfo& op1 = evalStack[evalStackTop - 2];
    EvalStackVarInfo& op2 = evalStack[evalStackTop - 1];
    
    if (op1.reduceType == I4 && op2.reduceType == I4) {
        ir->type = BinOpVarVarVar_Add_i4;
    } else if (op1.reduceType == I4 && op2.reduceType == I8) {
        // 需要先插入 ConvertVarVar_i4_i8 转换指令！
        CreateAddIR(irConv, ConvertVarVar_i4_i8);
        ir->type = BinOpVarVarVar_Add_i8;
    }
    // ... 更多组合
}
```

**建议**：类型追踪是 transform 中最复杂的部分，需要覆盖所有 IL 类型组合。

### 坑5：BasicBlock 划分与跳转指令 [!!!]

**问题**：我们的 demo 没有处理跳转指令（if/else/for/while）。真实 IL 有 br/brtrue/brfalse/switch 等跳转指令，需要先划分 BasicBlock，每个 BasicBlock 独立做栈分析。

**真实情况**：HybridCLR 的 transform 分为两阶段：
1. 构建 BasicBlock（基本块）
2. 逐块进行 IL→IR 转换

跳转目标需要转换为 IR 中的块索引，跨块的栈状态需要统一。

**建议**：实现跳转指令时，需要：
- 识别所有跳转目标，切分基本块
- 确保跳转前后栈深度一致
- 处理异常处理块（try/catch/finally）的栈状态

### 坑6：栈槽位复用导致的数据覆盖 [!!]

**问题**：我们的 transform 在二元运算后复用 op1 的栈槽位存储结果。如果后面还需要 op1 的原始值，就会被覆盖。

**真实情况**：这在 IL 语义中不会发生，因为 IL 是栈机器，`add` 指令弹出两个操作数后原始值就不在了。但如果 transform 实现有 bug，比如错误地跟踪了栈深度，可能导致槽位复用错误。

**建议**：确保 evalStack 的 push/pop 与 IL 语义完全一致。

---

## 解释器模块的坑

### 坑7：localVarBase 空间不足 [!!!]

**问题**：如果 `localVarSize` 计算错误，解释器写入 `localVarBase[ret]` 时会越界。

**真实情况**：HybridCLR 在 transform 阶段精确计算了需要的 `localVarSize`，但如果有 bug（比如栈深度计算错误），解释器就会内存越界。

**建议**：在 debug 模式下加 bounds check。

### 坑8：调用约定不匹配 [!!!]

**问题**：当解释器调用 AOT 方法时，需要按照 AOT 方法的调用约定传递参数。不同平台（x86/ARM64）、不同参数个数、不同参数类型（值类型/引用类型）的调用约定不同。

**真实情况**：HybridCLR 为此实现了大量 **instinct 函数**（原生实现的辅助函数），针对常见的方法签名提供优化路径。例如：
- `instinct_call_int_int_int` — 两个 int 参数返回 int
- `instinct_call_void_object` — 一个对象参数无返回值

不匹配的签名会导致参数传递错误，甚至栈损坏。

**建议**：生产实现中需要为每个平台、每个常见签名实现对应的调用桥接代码。

### 坏9：递归调用导致栈溢出 [!!]

**问题**：解释器方法是递归调用的（解释器中 CALL 另一个解释器方法 → 递归 Execute）。如果热更代码中有深递归，会导致 C++ 栈溢出。

**真实情况**：HybridCLR 的解释器是递归的，但 C# 的正常递归深度通常不会导致问题。对于极端深递归场景，这是需要考虑的限制。

**建议**：对于需要极深递归的场景，考虑改为迭代式解释器（尾调用优化）。

### 坑10：GC 安全 [!!!]

**问题**：解释器中分配的对象需要被 GC 正确追踪。如果解释器持有的对象引用没有被 GC 注册，对象可能被错误回收。

**真实情况**：HybridCLR 使用 il2cpp 原有的 `il2cpp::vm::Object::New` 分配对象，GC 机制与 AOT 代码完全一致。但解释器中的局部变量如果是对象引用，需要确保 GC 能扫描到 `localVarBase` 中的引用。

**关键点**：`localVarBase` 中可能混合存储值类型和引用类型。GC 需要知道哪些槽位是引用类型，这需要额外的类型信息。

**建议**：解释器需要维护一个 GC 映射表，记录每个 IR 指令执行后哪些栈槽位包含引用类型。

### 坑11：多线程安全 [!!!]

**问题**：IR 方法体的懒加载（首次调用时 transform）在多线程下不安全。两个线程同时首次调用同一个方法，可能同时执行 transform。

**真实情况**：HybridCLR 使用原子操作和锁来保证 IR 缓存的线程安全。

**建议**：使用 double-checked locking 或原子指针来保证 IR 缓存的线程安全初始化。

---

## 函数指针重定向的坑

### 坑12：虚函数/接口/委托的调用路径 [!!!]

**问题**：我们 demo 中只演示了直接调用。真实 C# 代码中有很多间接调用路径：
- 虚方法调用（通过 vtable）
- 接口调用
- 委托调用
- 反射调用
- 事件回调

**真实情况**：所有这些调用路径最终都会通过 MethodInfo 获取函数指针。但需要确保：
- 热更类型的 vtable 正确设置
- 热更委托的 Invoke 正确路由到解释器
- 反射 API 能正确找到热更方法

**建议**：逐一验证每种调用路径，确保都能到达解释器。

### 坑13：MethodInfo 地址稳定性 [!!]

**问题**：我们的 C# demo 用 `List<MethodInfo>` 存储，如果 list 扩容，所有 MethodInfo 引用都会失效。

**真实情况**：在 il2cpp 中，MethodInfo 由元数据管理器分配，地址是稳定的。但如果实现自己的方法注册表，需要注意这个问题。

**建议**：使用指针或稳定地址存储 MethodInfo。

---

## 泛型相关的坑

### 坑14：值类型泛型无法共享 [!!!]

**问题**：`List<引用类型>` 可以通过泛型共享工作（因为引用类型都是指针大小），但 `List<值类型>` 不行。如果热更代码中使用了 `List<热更值类型>`，会崩溃。

**真实情况**：这是 HybridCLR 需要补充元数据技术的原因。没有补充元数据，值类型泛型无法在运行时实例化。

**建议**：理解补充元数据的工作原理——它在运行时把 AOT 程序集的 IL 函数体"补充"回去，使得泛型方法可以被解释器实例化执行。

### 坑15：泛型方法实例化时机 [!!!]

**问题**：什么时候需要加载补充元数据？如果加载晚了，热更代码中已经用了某个泛型实例，会崩溃。

**真实情况**：HybridCLR 要求在热更代码加载之前，先调用 `RuntimeApi.LoadMetadataForAOTAssembly` 加载补充元数据。

**建议**：在游戏初始化阶段，按文档要求加载所有需要的补充元数据。

---

## 工程化坑

### 坑16：il2cpp 版本升级 [!!!]

**问题**：Unity 每个版本都可能修改 il2cpp 源码。HybridCLR 需要为每个 Unity 版本维护对应的 il2cpp_plus 分支。

**真实情况**：HybridCLR 支持 2019.4 ~ 6000.x 全系列 LTS 版本，每个版本都有对应的 il2cpp_plus 分支。这是维护成本最大的部分。

**建议**：升级 Unity 版本时，确认 HybridCLR 有对应支持。

### 坑17：编译时间增加 [!]

**问题**：HybridCLR 的 transform 和解释器代码会增加编译时间。

**建议**：使用预编译库（HybridCLR 在 iOS 上使用预编译的 libil2cpp.a）来减少编译时间。

### 坑18：调试困难 [!!]

**问题**：热更代码在解释器中执行，无法直接使用 C++ 断点调试。虽然有源码级调试支持，但配置复杂。

**建议**：按照官方文档配置 Standalone 调试工程，断点 `HiTransform::Transform` 和 `Interpreter::Execute` 进行跟踪。

---

## 坑严重程度图例

| 标记 | 含义 |
|------|------|
| [!] | 需要注意 |
| [!!] | 可能影响功能 |
| [!!!] | 可能导致崩溃 |
| [!!!!] | 架构级挑战，需要深入理解 |
