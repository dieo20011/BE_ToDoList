using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
﻿using Microsoft.AspNetCore.Mvc;
using ToDoList_FS.Model;

namespace ToDoList_FS.Controllers
{
    [Route("api/todo")]
    [ApiController, Authorize]
    public class ToDoController : BaseAPIController
    {
        private string Owner => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException();
        private readonly MongoDBService _mongoDBService;

        // Sử dụng Dependency Injection
        public ToDoController(MongoDBService mongoDBService)
        {
            _mongoDBService = mongoDBService;
        }

        [HttpGet("get/{id}")]
        public async Task<IActionResult> GetTodoList(string id, [FromQuery] int? status)
        {
            if (id != Owner) return Forbid();
            // Use the provided status or default to 0 (All) if not provided
            // Status values:
            // 0 = All (no filter)
            // 1 = Pending
            // 2 = InProgress
            // 3 = Done
            int statusValue = status ?? 3;
            var todos = await _mongoDBService.GetTodoList(id, statusValue);
            return SuccessResult(todos);
        }

        [HttpPost("add")]
        public async Task<IActionResult> AddTask([FromBody] TodoItemRequest todo)
        {
            if (todo.UserId != Owner) return Forbid();
            if (!ModelState.IsValid)
            {
                var errors = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
                return BadRequest(new { message = "Invalid data", errors });
            }
            // Ensure status is one of the valid values
            if (todo.Status < 1 || todo.Status > 3)
            {
                todo.Status = (int)Model.TaskStatus.Pending; // Default to Pending if invalid
            }
            var result = await _mongoDBService.AddTask(todo);
            
            if (result.IsSuccess)
            {
                return SuccessResult(result.Message);
            }
            
            return ErrorResult(result.Message);
        }

        [HttpPut("update/{id}")]
        public async Task<IActionResult> UpdateTask(string id, [FromBody] TodoItemRequest todo)
        {
            if (todo.UserId != Owner) return Forbid();
            if (!ModelState.IsValid)
            {
                var errors = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
                return BadRequest(new { message = "Invalid data", errors });
            }
            // Ensure status is one of the valid values
            if (todo.Status < 1 || todo.Status > 3)
            {
                todo.Status = (int)Model.TaskStatus.Pending; // Default to Pending if invalid
            }
            var result = await _mongoDBService.UpdateTask(id, todo);
            
            if (result.IsSuccess)
            {
                return SuccessResult(result.Message);
            }
            
            return ErrorResult(result.Message);
        }

        [HttpDelete("delete/{id}")]
        public async Task<IActionResult> DeleteTask(string id)
        {
            await _mongoDBService.DeleteTask(id, Owner);
            return SuccessResult("Xóa task thành công");
        }

        [HttpGet("task/{id}")]
        public async Task<IActionResult> GetTaskById(string id)
        {
            var task = await _mongoDBService.GetTaskById(id, Owner);
            if (task == null)
            {
                return NotFound("Task not found");
            }
            return SuccessResult(task);
        }
    }
}
