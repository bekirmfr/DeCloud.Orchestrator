// SPDX-License-Identifier: MIT
pragma solidity ^0.8.24;

import {Test} from "forge-std/Test.sol";
import {DeCloudPayouts} from "contracts/DeCloudPayouts.sol";
import {MockUSDC} from "../src/MockUSDC.sol";

/// Calls the contract at random and keeps its own, much simpler books: a list of
/// every addition with its time, and whether an emergency stop hit it.
contract PayoutsHandler is Test {
    struct Addition {
        uint256 amount;
        uint256 at;
        bool calledOff;
    }

    DeCloudPayouts public immutable payouts;
    address public immutable company;
    address[4] public payees;

    mapping(address => Addition[]) private _additions;
    mapping(address => uint256) public withdrawn;
    mapping(uint256 day => uint256) private _withdrawnOnDay;
    uint256 public totalAdded;
    uint256 public totalWithdrawn;

    constructor(DeCloudPayouts payouts_, address company_) {
        payouts = payouts_;
        company = company_;
        payees = [makeAddr("a"), makeAddr("b"), makeAddr("c"), makeAddr("d")];
    }

    function addEarnings(uint256 seed, uint128 amount, uint128[8] calldata rawParts, bool wrongBefore) external {
        address payee = payees[seed % payees.length];
        amount = uint128(bound(amount, 1, 3_000e6));

        DeCloudPayouts.Line[] memory lines = new DeCloudPayouts.Line[](1);
        lines[0].payee = payee;
        lines[0].amount = amount;
        lines[0].earnedBefore = uint128(earned(payee)) + (wrongBefore ? 1 : 0);
        uint128 rest = amount;
        for (uint256 i = 0; i < rawParts.length; ++i) {
            lines[0].parts[i] = uint128(bound(rawParts[i], 0, rest));
            rest -= lines[0].parts[i];
        }
        lines[0].parts[8] = rest;

        bool accepted = !wrongBefore && waiting(payee) == 0;
        address serverKey = payouts.serverKey();
        vm.prank(serverKey);
        payouts.addEarnings(lines);
        if (!accepted) return;
        _additions[payee].push(Addition(amount, block.timestamp, false));
        totalAdded += amount;
    }

    function withdraw(uint256 seed, uint256 amount) external {
        address payee = payees[seed % payees.length];
        uint256 available = earned(payee) - waiting(payee) - withdrawn[payee];
        // Sometimes a little too much.
        amount = bound(amount, 1, available + 1e6);

        uint256 day = block.timestamp / 1 days;
        bool overLimit = _withdrawnOnDay[day] + amount > payouts.dailyLimit();
        vm.prank(payee);
        if (amount > available || overLimit) {
            vm.expectRevert();
            payouts.withdraw(amount);
            return;
        }
        payouts.withdraw(amount);
        withdrawn[payee] += amount;
        totalWithdrawn += amount;
        _withdrawnOnDay[day] += amount;
        // The limit at this moment; lowering it later does not undo earlier withdrawals.
        assertLe(_withdrawnOnDay[day], payouts.dailyLimit());
    }

    function wait(uint256 time) external {
        skip(bound(time, 1, 30 hours));
    }

    function setDailyLimit(uint256 limit) external {
        vm.prank(company);
        payouts.setDailyLimit(bound(limit, 0, 5_000e6));
    }

    function emergencyStop(uint256 seed) external {
        if (seed % 8 != 0) return; // rare, or nothing would ever become free
        vm.startPrank(company);
        payouts.emergencyStop();
        payouts.setServerKey(makeAddr("next server key"));
        vm.stopPrank();
        for (uint256 p = 0; p < payees.length; ++p) {
            Addition[] storage list = _additions[payees[p]];
            for (uint256 i = 0; i < list.length; ++i) {
                if (block.timestamp < list[i].at + 24 hours) list[i].calledOff = true;
            }
        }
    }

    function earned(address payee) public view returns (uint256 sum) {
        Addition[] storage list = _additions[payee];
        for (uint256 i = 0; i < list.length; ++i) {
            if (!list[i].calledOff) sum += list[i].amount;
        }
    }

    function waiting(address payee) public view returns (uint256 sum) {
        Addition[] storage list = _additions[payee];
        for (uint256 i = 0; i < list.length; ++i) {
            if (!list[i].calledOff && block.timestamp < list[i].at + 24 hours) sum += list[i].amount;
        }
    }
}

contract DeCloudPayoutsInvariants is Test {
    uint256 constant FLOAT = 1e18;

    MockUSDC usdc;
    DeCloudPayouts payouts;
    PayoutsHandler handler;
    address company = makeAddr("company wallet");

    function setUp() public {
        vm.warp(1_800_000_000);
        usdc = new MockUSDC();
        payouts = new DeCloudPayouts(usdc, company, makeAddr("server key"), 1_000e6);
        usdc.faucet(company, FLOAT);
        vm.prank(company);
        usdc.approve(address(payouts), type(uint256).max);
        handler = new PayoutsHandler(payouts, company);
        targetContract(address(handler));
    }

    function invariant_the_contract_never_holds_money() public view {
        assertEq(usdc.balanceOf(address(payouts)), 0);
    }

    function invariant_money_only_moves_from_the_company_to_who_earned_it() public view {
        uint256 paid = 0;
        for (uint256 i = 0; i < 4; ++i) {
            address payee = handler.payees(i);
            assertEq(usdc.balanceOf(payee), handler.withdrawn(payee));
            assertLe(handler.withdrawn(payee), handler.earned(payee) - handler.waiting(payee));
            paid += usdc.balanceOf(payee);
        }
        assertEq(usdc.balanceOf(company), FLOAT - paid);
        assertEq(payouts.totalWithdrawn(), paid);
    }

    function invariant_the_contract_agrees_with_the_simple_books() public view {
        for (uint256 i = 0; i < 4; ++i) {
            address payee = handler.payees(i);
            (uint256 earned, uint256 withdrawn, uint256 available, uint256 waiting,) = payouts.earningsOf(payee);
            assertEq(earned, handler.earned(payee));
            assertEq(withdrawn, handler.withdrawn(payee));
            assertEq(waiting, handler.waiting(payee));
            assertEq(earned, withdrawn + available + waiting);
        }
        assertEq(payouts.totalAdded(), handler.totalAdded());
    }
}
